using System.Net;
using System.Text.Json;

namespace Haul.Core.Downloads;

/// <summary>A cookie from Haul's browser window, kept with a download it handed over.</summary>
public sealed record SessionCookie(string Name, string Value, string Domain, string Path = "/", bool Secure = false,
    DateTimeOffset? Expires = null);

/// <summary>
/// Downloads that Haul's browser window handed over: the user opened the page there (and passed whatever check it
/// asked for), so the download goes on with that window's cookies for its site and the page as its referrer.
/// Haul still says it's Haul: it carries the session on, it doesn't pretend to be the browser.
/// </summary>
public static class BrowserSession
{
    /// <summary>A client of its own for one download: the cookies go only where a browser would send them, redirects included.</summary>
    public static HttpClient CreateClient(IReadOnlyList<SessionCookie> cookies, string? referrer)
    {
        var container = new CookieContainer();
        foreach (var cookie in cookies)
        {
            if (cookie.Expires is { } expires && expires <= DateTimeOffset.Now)
            {
                continue;
            }
            try
            {
                container.Add(new Cookie(cookie.Name, cookie.Value, string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path, cookie.Domain)
                {
                    Secure = cookie.Secure,
                });
            }
            catch (CookieException)
            {
                // A cookie .NET won't take (odd characters in it): the rest still go.
            }
        }

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
            MaxConnectionsPerServer = 64,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            ConnectCallback = FastConnect.ConnectAsync,
            UseCookies = true,
            CookieContainer = container,
        };
        var http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Haul/1.0");
        if (Uri.TryCreate(referrer, UriKind.Absolute, out var page) && page.Scheme is "http" or "https")
        {
            http.DefaultRequestHeaders.Referrer = page;
        }
        return http;
    }

    internal static string? Serialize(List<SessionCookie>? cookies) =>
        cookies is null or { Count: 0 } ? null : JsonSerializer.Serialize(cookies);

    internal static List<SessionCookie>? Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<List<SessionCookie>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
