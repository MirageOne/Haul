using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haul.Core.Settings;

namespace Haul.Core.Accounts;

public enum AccountKind
{
    /// <summary>An access token, sent as "Authorization: Bearer …".</summary>
    Token,

    /// <summary>A user name and password, sent with HTTP Basic authentication.</summary>
    Password,
}

public sealed class Account
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>The site, e.g. "github.com". Also used for its subdomains.</summary>
    public required string Host { get; init; }

    public AccountKind Kind { get; init; }

    public string? UserName { get; init; }

    /// <summary>The token or password, encrypted for the current Windows user (DPAPI), base64.</summary>
    public required string ProtectedSecret { get; init; }

    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>Site accounts. Secrets never touch the disk unencrypted and are only sent over HTTPS.</summary>
public sealed class AccountStore
{
    private static readonly byte[] Entropy = "Haul.Accounts.v1"u8.ToArray();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly Lock _gate = new();
    private List<Account> _accounts;

    public AccountStore(string path)
    {
        _path = path;
        _accounts = Load();
    }

    public event EventHandler? Changed;

    public IReadOnlyList<Account> Accounts
    {
        get
        {
            lock (_gate)
            {
                return [.. _accounts];
            }
        }
    }

    public static string NormalizeHost(string input)
    {
        var text = input.Trim();
        if (Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out var uri))
        {
            text = uri.Host;
        }

        text = text.ToLowerInvariant();
        return text.StartsWith("www.") ? text[4..] : text;
    }

    public Account Add(string host, AccountKind kind, string? userName, string secret)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0 || !normalized.Contains('.'))
        {
            throw new ArgumentException("Enter a site address such as github.com.", nameof(host));
        }

        if (string.IsNullOrEmpty(secret))
        {
            throw new ArgumentException(kind == AccountKind.Token ? "Enter the token." : "Enter the password.", nameof(secret));
        }

        if (kind == AccountKind.Password && string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("Enter the user name.", nameof(userName));
        }

        var account = new Account
        {
            Host = normalized,
            Kind = kind,
            UserName = kind == AccountKind.Password ? userName!.Trim() : null,
            ProtectedSecret = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser)),
        };

        lock (_gate)
        {
            // One account per site: a new one replaces the old.
            _accounts.RemoveAll(a => a.Host == normalized);
            _accounts.Add(account);
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return account;
    }

    public void Remove(Guid id)
    {
        lock (_gate)
        {
            _accounts.RemoveAll(a => a.Id == id);
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The account for a URL's site (or a parent domain of it); only for HTTPS URLs.</summary>
    public Account? Find(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        lock (_gate)
        {
            return _accounts
                .Where(a => host == a.Host || host.EndsWith("." + a.Host, StringComparison.Ordinal))
                .MaxBy(a => a.Host.Length);
        }
    }

    public AuthenticationHeaderValue? AuthorizationFor(Uri uri)
    {
        var account = Find(uri);
        if (account is null)
        {
            return null;
        }

        string secret;
        try
        {
            secret = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(account.ProtectedSecret), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Encrypted by another Windows user or machine; unusable here.
            return null;
        }

        return account.Kind == AccountKind.Token
            ? new AuthenticationHeaderValue("Bearer", secret)
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.UserName}:{secret}")));
    }

    private List<Account> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(_path), Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
        }

        return [];
    }

    private void Save() => AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_accounts, Json));
}

/// <summary>Adds the matching account's credentials to outgoing requests.</summary>
public sealed class AccountHandler(AccountStore store) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // .NET drops the Authorization header when following a redirect, so credentials never follow a
        // download onto another site (e.g. a CDN).
        if (request.Headers.Authorization is null && request.RequestUri is { } uri && store.AuthorizationFor(uri) is { } auth)
        {
            request.Headers.Authorization = auth;
        }

        return base.SendAsync(request, cancellationToken);
    }
}
