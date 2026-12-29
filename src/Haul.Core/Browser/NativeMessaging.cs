using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Settings;

namespace Haul.Core.Browser;

/// <summary>
/// The browsers' native messaging format: each message is UTF-8 JSON after its length, a 32-bit number in the
/// machine's byte order (little-endian on Windows). Haul uses the same framing on its own pipe.
/// </summary>
public static class NativeMessaging
{
    /// <summary>Haul takes at most this much in one message (a page's links fit many times over).</summary>
    public const int MaxMessage = 8 * 1024 * 1024;

    /// <summary>The next message, or null when the other side closed.</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await stream.ReadAsync(header.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return read == 0 ? null : throw new EndOfStreamException("The message was cut off.");
            }
            read += n;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaxMessage)
        {
            throw new InvalidDataException($"A message of {length} bytes is more than Haul takes.");
        }
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return body;
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> json, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(json, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static Task WriteAsync(Stream stream, object value, CancellationToken cancellationToken) =>
        WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(value, BrowserRequests.Json), cancellationToken);
}

/// <summary>
/// What Haul does when the browser starts it as its native messaging host: it passes each message from the
/// extension on to the Haul that is running (over <see cref="BridgePipe"/>) and its answer back. Sending links
/// starts Haul when it isn't running; just asking how things are doesn't.
/// </summary>
public static class NativeHost
{
    /// <summary>The name the extension asks the browser for.</summary>
    public const string Name = "app.haul.bridge";

    /// <summary>The ID the extension has in Edge, Chrome and other Chromium browsers (fixed by the key in its manifest).</summary>
    public const string ChromiumExtensionId = "fnbgnahigeiodhmkaemikgidcefoedhc";

    /// <summary>
    /// The IDs the extension gets in the Edge Add-ons store and the Chrome Web Store. Each store gives its own ID
    /// (shown in its developer dashboard once the extension is uploaded); add them here so Haul lets those copies in.
    /// </summary>
    public static readonly IReadOnlyList<string> StoreExtensionIds = [];

    /// <summary>Every Chromium extension ID Haul lets in: the one loaded from Haul's folder, and the store copies.</summary>
    public static IReadOnlyList<string> ChromiumExtensionIds => [ChromiumExtensionId, .. StoreExtensionIds];

    /// <summary>The ID the extension has in Firefox, from Haul's folder or from Firefox Add-ons alike.</summary>
    public const string FirefoxExtensionId = "haul-extension@haul.app";

    /// <summary>
    /// Whether a browser started this process as its native messaging host: Chromium browsers pass the
    /// extension's origin, Firefox the path of Haul's host manifest and the extension's ID.
    /// </summary>
    public static bool IsBrowserLaunch(IReadOnlyList<string> args) =>
        args.Any(a => a.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
        || args.Count >= 2 && args[0].EndsWith(NativeHostRegistration.FirefoxManifestName, StringComparison.OrdinalIgnoreCase);

    /// <param name="connect">Connects to the running Haul; with true, starts it first if need be. Null if it can't.</param>
    public static async Task RunAsync(Stream input, Stream output, Func<bool, CancellationToken, Task<Stream?>> connect, CancellationToken cancellationToken)
    {
        while (await NativeMessaging.ReadAsync(input, cancellationToken).ConfigureAwait(false) is { } message)
        {
            byte[]? reply = null;
            try
            {
                var launch = TypeOf(message) is "links" or "download" or "stream";
                await using var haul = await connect(launch, cancellationToken).ConfigureAwait(false);
                if (haul is null)
                {
                    reply = Error(launch ? "Haul didn't start. Start it and try again." : "Haul isn't running.", running: false);
                }
                else
                {
                    await NativeMessaging.WriteAsync(haul, message, cancellationToken).ConfigureAwait(false);
                    reply = await NativeMessaging.ReadAsync(haul, cancellationToken).ConfigureAwait(false)
                        ?? Error("Haul didn't answer.", running: true);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or TimeoutException)
            {
                reply = Error("Couldn't reach Haul: " + ex.Message, running: false);
            }
            await NativeMessaging.WriteAsync(output, reply, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? TypeOf(byte[] message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static byte[] Error(string message, bool running) =>
        JsonSerializer.SerializeToUtf8Bytes(new { ok = false, running, error = message }, BrowserRequests.Json);
}

/// <summary>
/// The pipe the running Haul answers the extension's messages on (through <see cref="NativeHost"/>). Only the
/// same Windows user can open it, and it has a name of its own per user.
/// </summary>
public static class BridgePipe
{
    /// <summary>The pipe's name for the current Windows user.</summary>
    public static string Name { get; } = "Haul.Bridge." + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes((Environment.UserDomainName + "\\" + Environment.UserName).ToUpperInvariant())))[..16];

    /// <summary>
    /// Connects to the running Haul. When it isn't running and <paramref name="launch"/> is given, that starts it
    /// and this waits for it (up to <paramref name="startTimeout"/>). Null when there's no Haul to talk to.
    /// </summary>
    public static async Task<Stream?> ConnectAsync(string name, Action? launch, CancellationToken cancellationToken, TimeSpan? startTimeout = null)
    {
        if (await TryConnectAsync(name, 300, cancellationToken).ConfigureAwait(false) is { } pipe)
        {
            return pipe;
        }
        if (launch is null)
        {
            return null;
        }

        launch();
        var until = DateTime.UtcNow + (startTimeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < until)
        {
            if (await TryConnectAsync(name, 1000, cancellationToken).ConfigureAwait(false) is { } started)
            {
                return started;
            }
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private static async Task<Stream?> TryConnectAsync(string name, int timeoutMs, CancellationToken cancellationToken)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}

/// <summary>Serves <see cref="BridgePipe"/> in the running Haul: each connection is a message and its answer (or several).</summary>
public sealed class BridgePipeServer(string name, Func<byte[], CancellationToken, Task<byte[]>> handle) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public void Start() => _loop ??= Task.Run(() => AcceptAsync(_stop.Token));

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException)
            {
                // Another Haul (an older copy closing) still has it: try again shortly.
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                continue;
            }
            _ = ServeAsync(server, cancellationToken);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(1));
                while (await NativeMessaging.ReadAsync(pipe, timeout.Token).ConfigureAwait(false) is { } message)
                {
                    byte[] reply;
                    try
                    {
                        reply = await handle(message, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Whatever went wrong, the extension hears about it rather than waiting.
                        reply = JsonSerializer.SerializeToUtf8Bytes(new { ok = false, running = true, error = "Haul couldn't handle that: " + ex.Message }, BrowserRequests.Json);
                    }
                    await NativeMessaging.WriteAsync(pipe, reply, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        _stop.Dispose();
    }
}

/// <summary>What the running Haul answers the extension: <c>ping</c> (how things are) and <c>links</c> (add these).</summary>
public sealed class BrowserRequests(Func<HaulSettings> settings, Action<LinkDrop> addLinks, string version,
    Func<BrowserDownload, CancellationToken, Task<string?>>? takeDownload = null)
{
    private const int MaxCookies = 300;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Message(string? Type, string[]? Urls, string? Text, string? Package, string? Password, bool Start, string? Browser,
        string? Url, string? FinalUrl, string? Referrer, string? FileName, double? Size, string? Mime, string? Title, CookieMessage?[]? Cookies);

    /// <summary>A cookie as the browsers' cookies API gives it.</summary>
    private sealed record CookieMessage(string? Name, string? Value, string? Domain, string? Path, bool Secure, double? ExpirationDate);

    public async Task<byte[]> HandleAsync(byte[] message, CancellationToken cancellationToken) =>
        JsonSerializer.SerializeToUtf8Bytes(await AnswerAsync(message, cancellationToken).ConfigureAwait(false), Json);

    private async Task<object> AnswerAsync(byte[] json, CancellationToken cancellationToken)
    {
        Message? message;
        try
        {
            message = JsonSerializer.Deserialize<Message>(json, Json);
        }
        catch (JsonException)
        {
            return Fail("That isn't valid JSON.");
        }

        var enabled = settings().BrowserIntegration;
        switch (message?.Type)
        {
            case "ping":
                return new { ok = true, running = true, app = "Haul", version, enabled };

            case "links":
            {
                if (!enabled)
                {
                    return Fail("Browser integration is off in Haul's Settings.");
                }
                var text = string.Join('\n', (message.Urls ?? []).Append(message.Text ?? ""));
                var count = LinkExtractor.Extract(text).Count;
                if (count == 0)
                {
                    return Fail("No links found.");
                }
                addLinks(new LinkDrop(text, Blank(message.Package), Blank(message.Password), message.Start, BrowserName(message)));
                return new { ok = true, running = true, links = count };
            }

            case "stream":
            {
                if (!enabled)
                {
                    return Fail("Browser integration is off in Haul's Settings.");
                }
                if (WebAddress(message.Url) is not { } stream || !Video.StreamsPlugin.IsStream(stream))
                {
                    return Fail("That isn't a stream Haul can save.");
                }
                addLinks(new LinkDrop("", null, null, message.Start, BrowserName(message))
                {
                    Links = [Video.StreamsPlugin.Link(stream, Blank(message.Title), WebAddress(message.Referrer)?.AbsoluteUri)],
                });
                return new { ok = true, running = true, links = 1 };
            }

            case "download" when takeDownload is not null:
            {
                if (!enabled)
                {
                    return Fail("Browser integration is off in Haul's Settings.");
                }
                if (WebAddress(message.Url) is not { } url)
                {
                    return Fail("No links found.");
                }
                var reason = await takeDownload(new BrowserDownload(url, WebAddress(message.FinalUrl), WebAddress(message.Referrer)?.AbsoluteUri,
                    Blank(message.FileName), message.Size is > 0 and < long.MaxValue ? (long)message.Size : -1, Blank(message.Mime),
                    [.. (message.Cookies ?? []).OfType<CookieMessage>().Take(MaxCookies)
                        .Where(c => !string.IsNullOrEmpty(c.Name) && !string.IsNullOrEmpty(c.Domain))
                        .Select(c => new SessionCookie(c.Name!, c.Value ?? "", c.Domain!, c.Path ?? "/", c.Secure,
                            c.ExpirationDate is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(c.ExpirationDate * 1000)) : null))],
                    BrowserName(message)), cancellationToken).ConfigureAwait(false);
                return reason is null ? new { ok = true, running = true, links = 1 } : Fail(reason);
            }

            default:
                return Fail("Haul doesn't know that request.");
        }
    }

    private static object Fail(string error) => new { ok = false, running = true, error };

    private static string BrowserName(Message message) =>
        Blank(message.Browser) is { } name ? name[..Math.Min(name.Length, 60)] : "your browser";

    private static Uri? WebAddress(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>
/// Tells the browsers where Haul's native messaging host is, for the current Windows user only: a host manifest
/// for Chromium browsers and one for Firefox, and a registry entry per browser pointing at it. Done on every
/// start, so it follows Haul if it moves.
/// </summary>
public static class NativeHostRegistration
{
    public const string ChromiumManifestName = NativeHost.Name + ".chromium.json";
    public const string FirefoxManifestName = NativeHost.Name + ".firefox.json";

    /// <summary>Where each browser looks (under HKEY_CURRENT_USER), and whether it's Firefox.</summary>
    public static readonly IReadOnlyList<(string Key, bool Firefox)> Browsers =
    [
        (@"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeHost.Name, false),
        (@"Software\Google\Chrome\NativeMessagingHosts\" + NativeHost.Name, false), // also read by Opera and Vivaldi
        (@"Software\Chromium\NativeMessagingHosts\" + NativeHost.Name, false),
        (@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + NativeHost.Name, false),
        (@"Software\Mozilla\NativeMessagingHosts\" + NativeHost.Name, true),
    ];

    /// <summary>The host manifest: Haul's path, and the extensions allowed to start it.</summary>
    public static string Manifest(string exePath, bool firefox)
    {
        var description = "Haul, the download manager: takes links from the Haul extension.";
        object manifest = firefox
            ? new { name = NativeHost.Name, description, path = exePath, type = "stdio", allowed_extensions = new[] { NativeHost.FirefoxExtensionId } }
            : new { name = NativeHost.Name, description, path = exePath, type = "stdio", allowed_origins = NativeHost.ChromiumExtensionIds.Select(id => $"chrome-extension://{id}/").ToArray() };
        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Writes the manifests into <paramref name="directory"/> and points each browser at them.</summary>
    /// <param name="setRegistry">Sets a key's default value under HKEY_CURRENT_USER; replaceable for tests.</param>
    public static void Register(string exePath, string directory, Action<string, string>? setRegistry = null)
    {
        Directory.CreateDirectory(directory);
        var chromium = Path.Combine(directory, ChromiumManifestName);
        var firefox = Path.Combine(directory, FirefoxManifestName);
        WriteIfChanged(chromium, Manifest(exePath, firefox: false));
        WriteIfChanged(firefox, Manifest(exePath, firefox: true));

        setRegistry ??= SetCurrentUserDefault;
        foreach (var (key, isFirefox) in Browsers)
        {
            setRegistry(key, isFirefox ? firefox : chromium);
        }
    }

    private static void WriteIfChanged(string path, string content)
    {
        if (!File.Exists(path) || File.ReadAllText(path) != content)
        {
            AtomicFile.WriteAllText(path, content);
        }
    }

    private static void SetCurrentUserDefault(string key, string value)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var subKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key);
        if (subKey.GetValue(null) as string != value)
        {
            subKey.SetValue(null, value);
        }
    }
}
