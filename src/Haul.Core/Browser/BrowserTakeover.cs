using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Util;

namespace Haul.Core.Browser;

/// <summary>A download the browser started, offered to Haul by the extension.</summary>
/// <param name="Url">The address that was clicked.</param>
/// <param name="FinalUrl">Where that led, if anywhere else.</param>
/// <param name="Mime">What the browser was told it is.</param>
/// <param name="Cookies">The browser's cookies for those addresses, if the user lets the extension send them.</param>
public sealed record BrowserDownload(Uri Url, Uri? FinalUrl, string? Referrer, string? FileName, long Size, string? Mime,
    IReadOnlyList<SessionCookie> Cookies, string Browser);

/// <summary>
/// Takes downloads over from the browser, but only once it's sure to get the same file: otherwise (a sign-in it
/// doesn't have, a one-time link, a form's answer) the browser keeps the download.
/// </summary>
public sealed class BrowserTakeover(HttpClient http, DownloadManager downloads)
{
    private static readonly TimeSpan PerTry = TimeSpan.FromSeconds(10);

    /// <summary>The browser's download waits meanwhile, so not for long.</summary>
    private static readonly TimeSpan Overall = TimeSpan.FromSeconds(20);

    /// <summary>Raised (on any thread) with the name of each download taken over, and the browser it came from.</summary>
    public event Action<string, string>? Taken;

    /// <summary>Takes the download over. Returns why not, or null.</summary>
    public async Task<string?> TakeAsync(BrowserDownload download, CancellationToken cancellationToken)
    {
        // The clicked address first: where it led is often signed and expires, which would spoil resuming.
        var addresses = new[] { download.Url, download.FinalUrl ?? download.Url }.Distinct().ToList();
        var sessions = new List<(IReadOnlyList<SessionCookie>? Cookies, string? Referrer)>();
        if (download.Cookies.Count > 0)
        {
            sessions.Add((download.Cookies, download.Referrer));
        }
        sessions.Add((null, null)); // as Haul itself, with the accounts it has
        if (download.Cookies.Count == 0 && download.Referrer is not null)
        {
            sessions.Add((null, download.Referrer));
        }

        var started = Environment.TickCount64;
        foreach (var (cookies, referrer) in sessions)
        {
            using var session = cookies is null && referrer is null ? null : BrowserSession.CreateClient(cookies ?? [], referrer);
            foreach (var address in addresses)
            {
                var left = Overall - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
                if (left <= TimeSpan.Zero)
                {
                    return "The site took too long to answer Haul.";
                }
                if (await ProbeAsync(session ?? http, address, left < PerTry ? left : PerTry, cancellationToken).ConfigureAwait(false) is not { } probe || !IsSameFile(download, probe))
                {
                    continue;
                }

                var request = new DownloadRequest(address.AbsoluteUri)
                {
                    FileName = string.IsNullOrWhiteSpace(download.FileName) ? probe.FileName : download.FileName,
                    Package = LinkExtractor.SuggestPackage(string.IsNullOrWhiteSpace(download.FileName) ? probe.FileName : download.FileName),
                    Size = probe.Size,
                    SupportsRanges = probe.SupportsRanges,
                    Cookies = cookies,
                    Referrer = referrer,
                };
                if (downloads.Revive(request) is null
                    && downloads.FindDuplicate(request) is not { Kind: DuplicateKind.InList, Item.Status: not DownloadStatus.Failed })
                {
                    downloads.Add([request]);
                }
                Taken?.Invoke(request.FileName!, download.Browser);
                return null;
            }
        }
        return "The site gives this file only to the browser.";
    }

    private static bool IsSameFile(BrowserDownload download, ProbeResult probe)
    {
        if (download.Size > 0 && probe.Size > 0 && download.Size != probe.Size)
        {
            return false;
        }
        // A web page instead of the file: "please sign in".
        return !IsPage(probe.ContentType) || IsPage(download.Mime);

        static bool IsPage(string? type) => type is not null
            && (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) || type.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ProbeResult?> ProbeAsync(HttpClient client, Uri address, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            return await LinkProbe.ProbeAsync(client, address, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SourceException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
