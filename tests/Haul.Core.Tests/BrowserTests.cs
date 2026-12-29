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
    private readonly ConcurrentQueue<LinkDrop> _drops = new();
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private BrowserBridge _bridge = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _bridge = new BrowserBridge(_drops.Enqueue, port: 0, now: () => _now);
        Assert.Null(await _bridge.ApplyAsync(true));
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_bridge.ListeningPort}/") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _bridge.DisposeAsync();
    }

    [Fact]
    public async Task The_old_extension_endpoints_are_gone()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("haul/pair", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("haul/links", new StringContent("{}"))).StatusCode);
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
    [Theory]
    [InlineData(BrowserFamily.Chromium)]
    [InlineData(BrowserFamily.Firefox)]
    public void The_extension_is_built_in_and_complete(BrowserFamily family)
    {
        using var dir = new TempDir();
        var folder = BrowserExtension.ExtractTo(Path.Combine(dir.Path, "ext"), family);
        Assert.Contains("manifest.json", BrowserExtension.Files);

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
        var root = manifest.RootElement;
        Assert.Equal(3, root.GetProperty("manifest_version").GetInt32());
        Assert.False(root.TryGetProperty("host_permissions", out _)); // no site access at all
        Assert.Contains("nativeMessaging", root.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("downloads", root.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["downloads", "cookies"], root.GetProperty("optional_permissions").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("keep.js", BrowserExtension.Files); // registered from the background script

        var background = root.GetProperty("background");
        IEnumerable<string> referenced = root.GetProperty("icons").EnumerateObject().Select(p => p.Value.GetString()!)
            .Append(root.GetProperty("action").GetProperty("default_popup").GetString()!);
        if (family == BrowserFamily.Chromium)
        {
            // The key fixes the ID Haul lets in.
            var key = Convert.FromBase64String(root.GetProperty("key").GetString()!);
            var id = string.Concat(System.Security.Cryptography.SHA256.HashData(key).Take(16).SelectMany(b => new[] { b >> 4, b & 15 }).Select(n => (char)('a' + n)));
            Assert.Equal(NativeHost.ChromiumExtensionId, id);
            Assert.False(root.TryGetProperty("browser_specific_settings", out _));
            Assert.False(background.TryGetProperty("scripts", out _));
            referenced = referenced.Append(background.GetProperty("service_worker").GetString()!);
        }
        else
        {
            Assert.Equal(NativeHost.FirefoxExtensionId, root.GetProperty("browser_specific_settings").GetProperty("gecko").GetProperty("id").GetString());
            Assert.False(root.TryGetProperty("key", out _));
            Assert.False(background.TryGetProperty("service_worker", out _));
            referenced = referenced.Concat(background.GetProperty("scripts").EnumerateArray().Select(e => e.GetString()!));
        }

        foreach (var file in referenced)
        {
            Assert.True(File.Exists(Path.Combine(folder, file)), file);
        }
        Assert.Contains("popup.js", File.ReadAllText(Path.Combine(folder, "popup.html")));
        var haul = File.ReadAllText(Path.Combine(folder, "haul.js"));
        Assert.Contains($"\"{NativeHost.Name}\"", haul);
        Assert.DoesNotContain("9666", haul);
        Assert.True(new FileInfo(Path.Combine(folder, "icons", "icon128.png")).Length > 100);
    }
    [Theory]
    [InlineData(BrowserFamily.Chromium)]
    [InlineData(BrowserFamily.Firefox)]
    public void The_store_package_has_the_manifest_at_its_root_and_no_key(BrowserFamily family)
    {
        using var dir = new TempDir();
        var zip = Path.Combine(dir.Path, "store", "haul.zip");
        BrowserExtension.WriteStorePackage(zip, family);
        BrowserExtension.WriteStorePackage(zip, family); // replaces an older one

        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Equal(BrowserExtension.Files.Order(StringComparer.Ordinal), archive.Entries.Select(e => e.FullName));
        using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
        var root = manifest.RootElement;
        Assert.False(root.TryGetProperty("key", out _)); // the store gives the ID; the Chrome Web Store refuses a key
        Assert.Equal(family == BrowserFamily.Firefox, root.TryGetProperty("browser_specific_settings", out _));
        Assert.Equal(family == BrowserFamily.Chromium, root.GetProperty("background").TryGetProperty("service_worker", out _));
    }

    [Fact]
    public void Haul_lets_in_the_extension_from_its_folder_and_any_store_copies()
    {
        Assert.Equal(NativeHost.ChromiumExtensionId, NativeHost.ChromiumExtensionIds[0]);
        Assert.Equal([NativeHost.ChromiumExtensionId, .. NativeHost.StoreExtensionIds], NativeHost.ChromiumExtensionIds);
        using var manifest = JsonDocument.Parse(NativeHostRegistration.Manifest(@"C:\Haul\Haul.exe", firefox: false));
        Assert.Equal(NativeHost.ChromiumExtensionIds.Select(id => $"chrome-extension://{id}/"),
            manifest.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(e => e.GetString()));
    }
}
