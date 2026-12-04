using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Settings;

namespace Haul.Core.Archives;

/// <summary>
/// Passwords to try on encrypted archives. The whole list is stored encrypted for the current Windows
/// user (DPAPI). The most recently successful password comes first, so it is tried first next time.
/// </summary>
public sealed class PasswordStore
{
    private static readonly byte[] Entropy = "Haul.ArchivePasswords.v1"u8.ToArray();

    private readonly string? _path;
    private readonly Lock _gate = new();
    private readonly List<string> _passwords;

    /// <param name="path">Where to keep the list; null keeps it in memory only.</param>
    public PasswordStore(string? path)
    {
        _path = path;
        _passwords = Load();
    }

    public event EventHandler? Changed;

    public IReadOnlyList<string> Passwords
    {
        get
        {
            lock (_gate)
            {
                return [.. _passwords];
            }
        }
    }

    /// <summary>Adds a password, or moves it to the front if it is already listed.</summary>
    public void Add(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return;
        }

        lock (_gate)
        {
            if (_passwords.Count > 0 && _passwords[0] == password)
            {
                return;
            }
            _passwords.Remove(password);
            _passwords.Insert(0, password);
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string password)
    {
        lock (_gate)
        {
            if (!_passwords.Remove(password))
            {
                return;
            }
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<string> Load()
    {
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                var plain = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(_path)), Entropy, DataProtectionScope.CurrentUser);
                return JsonSerializer.Deserialize<List<string>>(plain) ?? [];
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or FormatException)
        {
            // Written by another Windows user or damaged: start over.
        }

        return [];
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        var cipher = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_passwords), Entropy, DataProtectionScope.CurrentUser);
        AtomicFile.WriteAllText(_path, Convert.ToBase64String(cipher));
    }
}
