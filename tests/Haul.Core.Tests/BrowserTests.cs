using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Haul.Core.Browser;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class ClickNLoadTests
{
    [Fact]
    public void Encrypted_links_are_read_with_the_key_from_the_function()
    {
        var key = "1234567890987654"u8.ToArray();
        var (crypted, jk) = ClickNLoad.Encrypt("https://a.test/1.rar\r\nhttps://a.test/2.rar", key);
        Assert.Equal("https://a.test/1.rar\r\nhttps://a.test/2.rar", ClickNLoad.Decrypt(crypted, jk));

        // As sites write it, with other code around.
        Assert.NotNull(ClickNLoad.Decrypt(crypted, $"function f(){{ var x = 1; return \"{Convert.ToHexString(key)}\" ; }}"));
    }

    [Theory]
    [InlineData("function f(){ return makeKey(); }")]
    [InlineData("function f(){ return '1234'; }")]
    [InlineData("")]
    public void Keys_that_would_need_running_code_are_refused(string jk)
    {
        var (crypted, _) = ClickNLoad.Encrypt("https://a.test/x", "1234567890987654"u8.ToArray());
        Assert.Null(ClickNLoad.Decrypt(crypted, jk));
    }

    [Fact]
    public void Damaged_data_is_refused()
    {
        var jk = "function f(){ return '31323334353637383930393837363534';}";
        Assert.Null(ClickNLoad.Decrypt("not base64!!", jk));
        Assert.Null(ClickNLoad.Decrypt(Convert.ToBase64String(new byte[5]), jk));
    }

    [Fact]
    public void Forms_are_parsed()
    {
        var form = ClickNLoad.ParseForm("urls=https%3A%2F%2Fa.test%2Fx%0Ahttps%3A%2F%2Fb.test%2Fy&package=My+files&passwords=&broken=%zz");
        Assert.Equal("https://a.test/x\nhttps://b.test/y", form["urls"]);
        Assert.Equal("My files", form["package"]);
        Assert.Equal("", form["passwords"]);
        Assert.Equal("%zz", form["broken"]);
    }
}

/// <summary>The bridge the browser extension and Click'n'Load buttons talk to, over real HTTP.</summary>
public sealed class BrowserBridgeTests : IAsyncLifetime
{
    private const string Extension = "chrome-extension://abcdefghijklmnop";

    private readonly HaulSettings _settings = new();
    private readonly ConcurrentQueue<LinkDrop> _drops = new();
    private readonly ConcurrentQueue<string> _asked = new();
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private bool? _answer = true;
    private BrowserBridge _bridge = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _bridge = new BrowserBridge(() => _settings, _drops.Enqueue,
            (origin, name) =>
            {
                _asked.Enqueue($"{name} {origin}");
                return Task.FromResult(_answer);
            },
            browser => _settings.PairedBrowsers.Add(browser), "1.2.3", port: 0, now: () => _now);
        Assert.Null(await _bridge.ApplyAsync(true));
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_bridge.ListeningPort}/") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _bridge.DisposeAsync();
    }

    private static HttpRequestMessage Post(string path, object? body, string? origin = Extension, string? token = null, string? named = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        if (named is not null)
        {
            request.Headers.Add("X-Haul-Extension", named);
        }
        if (token is not null)
        {
            request.Headers.Add("Authorization", "Bearer " + token);
        }
        return request;
    }

    private async Task<string> Pair(string origin = Extension)
    {
        var response = await _http.SendAsync(Post("haul/pair", new { name = "Microsoft Edge" }, origin));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task An_extension_pairs_once_allowed_and_then_sends_links()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Post("haul/links", new { urls = new[] { "https://a.test/x.zip" } }))).StatusCode);

        var token = await Pair();
        Assert.Equal($"Microsoft Edge {Extension}", Assert.Single(_asked));
        var saved = Assert.Single(_settings.PairedBrowsers);
        Assert.Equal(Extension, saved.Origin);
        Assert.NotEqual(token, saved.TokenHash); // only a hash is kept
        Assert.Equal(BrowserBridge.HashToken(token), saved.TokenHash);

        using (var ping = JsonDocument.Parse(await (await _http.SendAsync(Post("haul/ping", null, token: token))).Content.ReadAsStringAsync()))
        {
            Assert.Equal("Haul", ping.RootElement.GetProperty("app").GetString());
            Assert.True(ping.RootElement.GetProperty("paired").GetBoolean());
        }

        var response = await _http.SendAsync(Post("haul/links", new { urls = new[] { "https://a.test/x.zip" }, text = "and https://b.test/y.zip", start = true }, token: token));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var drop = Assert.Single(_drops);
        Assert.True(drop.Start);
        Assert.Equal("Microsoft Edge", drop.Source);
        Assert.Contains("https://b.test/y.zip", drop.Text);

        // The token works only from that extension.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Post("haul/links", new { urls = new[] { "https://a.test/z" } }, "chrome-extension://someoneelse", token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Post("haul/links", new { urls = new[] { "https://a.test/z" } }, "https://evil.test", token))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("haul/links", new { text = "no links" }, token: token))).StatusCode);
    }

    [Fact]
    public async Task A_browser_without_origin_on_extension_requests_is_known_by_its_header()
    {
        var response = await _http.SendAsync(Post("haul/pair", new { name = "Firefox" }, origin: null, named: "moz-extension://1234-5678/"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("moz-extension://1234-5678", Assert.Single(_settings.PairedBrowsers).Origin);

        // A web page can't borrow the header: its own Origin gives it away.
        _asked.Clear();
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("haul/pair", new { name = "x" }, "https://evil.test", named: "moz-extension://1234-5678"))).StatusCode);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task Web_pages_can_not_pair_and_a_no_holds_for_a_minute()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("haul/pair", new { name = "x" }, "https://evil.test"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("haul/pair", new { name = "x" }, origin: null))).StatusCode);
        Assert.Empty(_asked);

        _answer = null; // Haul couldn't ask
        Assert.Equal(HttpStatusCode.Conflict, (await _http.SendAsync(Post("haul/pair", new { name = "Edge" }))).StatusCode);

        _answer = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("haul/pair", new { name = "Edge" }))).StatusCode);
        _answer = true;
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("haul/pair", new { name = "Edge" }))).StatusCode); // not asked again yet
        Assert.Equal(2, _asked.Count);

        _now = _now.AddMinutes(1.1);
        await Pair();
        Assert.Single(_settings.PairedBrowsers);
    }

    private static FormUrlEncodedContent Form(params (string, string)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));

    [Fact]
    public async Task Click_n_load_links_go_to_the_link_grabber()
    {
        Assert.Contains("jdownloader=true", await _http.GetStringAsync("jdcheck.js"));
        Assert.Equal("JDownloader", await _http.GetStringAsync("flash/"));

        var plain = new HttpRequestMessage(HttpMethod.Post, "flash/add")
        {
            Content = Form(("urls", "https://a.test/1.zip\r\nhttps://a.test/2.zip"), ("package", "Holiday"), ("passwords", "secret"), ("source", "https://site.test/page")),
        };
        Assert.Equal("success", (await (await _http.SendAsync(plain)).Content.ReadAsStringAsync()).Trim());
        var drop = Assert.Single(_drops);
        Assert.False(drop.Start);
        Assert.Equal("Holiday", drop.Package);
        Assert.Equal("secret", drop.Password);
        Assert.Equal("Click'n'Load from site.test", drop.Source);

        var (crypted, jk) = ClickNLoad.Encrypt("https://a.test/3.zip", "abcdefghijklmnop"u8.ToArray());
        var encrypted = new HttpRequestMessage(HttpMethod.Post, "flash/addcrypted2") { Content = Form(("crypted", crypted), ("jk", jk)) };
        encrypted.Headers.Referrer = new Uri("https://other.test/x");
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(encrypted)).StatusCode);
        Assert.Equal(2, _drops.Count);
        Assert.Equal("Click'n'Load from other.test", _drops.Last().Source);
        Assert.Contains("https://a.test/3.zip", _drops.Last().Text);

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("flash/addcrypted2", Form(("crypted", crypted), ("jk", "function f(){return k();}")))).StatusCode);
    }

    [Fact]
    public async Task Click_n_load_is_limited_to_a_few_a_minute()
    {
        for (var i = 0; i < BrowserBridge.MaxClickNLoadPerMinute; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync("flash/add", Form(("urls", $"https://a.test/{i}")))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _http.PostAsync("flash/add", Form(("urls", "https://a.test/more")))).StatusCode);
        _now = _now.AddMinutes(1.1);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync("flash/add", Form(("urls", "https://a.test/later")))).StatusCode);
    }

    [Fact]
    public async Task Other_host_names_are_refused()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "jdcheck.js");
        request.Headers.Host = "attacker.test";
        Assert.Equal((HttpStatusCode)421, (await _http.SendAsync(request)).StatusCode);

        request = new HttpRequestMessage(HttpMethod.Get, "jdcheck.js");
        request.Headers.Host = $"localhost:{_bridge.ListeningPort}";
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(request)).StatusCode);
    }
}

public sealed class BrowserExtensionTests
{
    [Fact]
    public void The_extension_is_built_in_and_complete()
    {
        using var dir = new TempDir();
        var folder = BrowserExtension.ExtractTo(Path.Combine(dir.Path, "ext"));
        Assert.Contains("manifest.json", BrowserExtension.Files);

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
        var root = manifest.RootElement;
        Assert.Equal(3, root.GetProperty("manifest_version").GetInt32());
        Assert.Equal(["http://127.0.0.1:9666/*"], root.GetProperty("host_permissions").EnumerateArray().Select(e => e.GetString()));

        // Everything the manifest points at is there.
        var referenced = root.GetProperty("icons").EnumerateObject().Select(p => p.Value.GetString()!)
            .Append(root.GetProperty("action").GetProperty("default_popup").GetString()!)
            .Append(root.GetProperty("background").GetProperty("service_worker").GetString()!)
            .Concat(root.GetProperty("background").GetProperty("scripts").EnumerateArray().Select(e => e.GetString()!));
        foreach (var file in referenced)
        {
            Assert.True(File.Exists(Path.Combine(folder, file)), file);
        }
        Assert.Contains("popup.js", File.ReadAllText(Path.Combine(folder, "popup.html")));
        Assert.Contains("127.0.0.1:9666", File.ReadAllText(Path.Combine(folder, "haul.js")));
        Assert.True(new FileInfo(Path.Combine(folder, "icons", "icon128.png")).Length > 100);
    }
}
