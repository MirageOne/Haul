using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Haul.Core.Browser;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class NativeMessagingTests
{
    private readonly HaulSettings _settings = new();
    private readonly ConcurrentQueue<LinkDrop> _drops = new();

    private BrowserRequests Requests() => new(() => _settings, _drops.Enqueue, "1.2.3");

    private byte[] Answer(byte[] message) => Requests().HandleAsync(message, CancellationToken.None).GetAwaiter().GetResult();

    private static byte[] Json(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    private static JsonElement Parse(byte[] json) => JsonDocument.Parse(json).RootElement;

    // ---- Framing ----

    [Fact]
    public async Task Messages_are_framed_by_their_length_in_little_endian()
    {
        var stream = new MemoryStream();
        await NativeMessaging.WriteAsync(stream, Encoding.UTF8.GetBytes("{\"a\":1}"), default);
        Assert.Equal(new byte[] { 7, 0, 0, 0 }, stream.ToArray()[..4]);

        await NativeMessaging.WriteAsync(stream, new { type = "ping" }, default);
        stream.Position = 0;
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString((await NativeMessaging.ReadAsync(stream, default))!));
        Assert.Equal("ping", Parse((await NativeMessaging.ReadAsync(stream, default))!).GetProperty("type").GetString());
        Assert.Null(await NativeMessaging.ReadAsync(stream, default)); // the other side closed
    }

    [Fact]
    public async Task An_oversized_or_cut_off_message_is_refused()
    {
        var huge = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]);
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeMessaging.ReadAsync(huge, default));

        var cut = new MemoryStream([10, 0, 0, 0, (byte)'{']);
        await Assert.ThrowsAnyAsync<EndOfStreamException>(() => NativeMessaging.ReadAsync(cut, default));
    }

    // ---- What Haul answers ----

    [Fact]
    public void A_ping_says_Haul_is_there_and_whether_it_takes_links()
    {
        var answer = Parse(Answer(Json(new { type = "ping" })));
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("1.2.3", answer.GetProperty("version").GetString());
        Assert.True(answer.GetProperty("enabled").GetBoolean());

        _settings.BrowserIntegration = false;
        Assert.False(Parse(Answer(Json(new { type = "ping" }))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void Links_go_to_Haul_with_the_browser_they_came_from()
    {
        var answer = Parse(Answer(Json(new
        {
            type = "links", urls = new[] { "https://a.test/x.zip" }, text = "and https://b.test/y.zip", start = true, browser = "Firefox", package = " Holiday ",
        })));
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal(2, answer.GetProperty("links").GetInt32());
        var drop = Assert.Single(_drops);
        Assert.True(drop.Start);
        Assert.Equal("Firefox", drop.Source);
        Assert.Equal("Holiday", drop.Package);
        Assert.Contains("https://b.test/y.zip", drop.Text);
    }

    [Fact]
    public void No_links_bad_JSON_unknown_requests_and_a_turned_off_integration_get_a_reason()
    {
        string Error(byte[] message) => Parse(Answer(message)).GetProperty("error").GetString()!;
        Assert.Equal("No links found.", Error(Json(new { type = "links", text = "nothing here" })));
        Assert.Equal("That isn't valid JSON.", Error("{nope"u8.ToArray()));
        Assert.Equal("Haul doesn't know that request.", Error(Json(new { type = "format-disk" })));

        _settings.BrowserIntegration = false;
        Assert.Equal("Browser integration is off in Haul's Settings.", Error(Json(new { type = "links", urls = new[] { "https://a.test/x" } })));
        Assert.Empty(_drops);
    }

    // ---- The helper the browser starts ----

    [Theory]
    [InlineData(new[] { "chrome-extension://fnbgnahigeiodhmkaemikgidcefoedhc/", "--parent-window=0" }, true)]
    [InlineData(new[] { @"C:\Users\x\AppData\Local\Haul\native-messaging\app.haul.bridge.firefox.json", "haul-extension@haul.app" }, true)]
    [InlineData(new[] { "https://example.com/file.zip" }, false)]
    [InlineData(new string[0], false)]
    public void A_browser_launch_is_told_apart_from_links_on_the_command_line(string[] args, bool expected)
    {
        Assert.Equal(expected, NativeHost.IsBrowserLaunch(args));
    }

    [Fact]
    public async Task The_helper_passes_messages_to_the_running_Haul_over_its_pipe()
    {
        var pipe = "Haul.Test." + Guid.NewGuid().ToString("N");
        await using var server = new BridgePipeServer(pipe, Requests().HandleAsync);
        server.Start();

        var replies = await RunHostAsync([new { type = "ping" }, new { type = "links", urls = new[] { "https://a.test/x.zip" }, browser = "Microsoft Edge" }],
            (launch, token) => BridgePipe.ConnectAsync(pipe, null, token));

        Assert.Equal(2, replies.Count);
        Assert.True(replies[0].GetProperty("running").GetBoolean());
        Assert.Equal(1, replies[1].GetProperty("links").GetInt32());
        Assert.Equal("Microsoft Edge", Assert.Single(_drops).Source);
    }

    [Fact]
    public async Task Links_start_Haul_when_it_isnt_running_but_a_ping_doesnt()
    {
        var pipe = "Haul.Test." + Guid.NewGuid().ToString("N");
        BridgePipeServer? started = null;
        var launches = 0;
        void Launch()
        {
            launches++;
            started = new BridgePipeServer(pipe, Requests().HandleAsync);
            started.Start();
        }

        try
        {
            var replies = await RunHostAsync([new { type = "ping" }, new { type = "links", urls = new[] { "https://a.test/x.zip" } }],
                (launch, token) => BridgePipe.ConnectAsync(pipe, launch ? Launch : null, token, TimeSpan.FromSeconds(10)));

            Assert.False(replies[0].GetProperty("ok").GetBoolean());
            Assert.False(replies[0].GetProperty("running").GetBoolean());
            Assert.Equal("Haul isn't running.", replies[0].GetProperty("error").GetString());
            Assert.True(replies[1].GetProperty("ok").GetBoolean());
            Assert.Equal(1, launches);
            Assert.Single(_drops);
        }
        finally
        {
            if (started is not null)
            {
                await started.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task When_Haul_doesnt_start_the_extension_hears_so()
    {
        var replies = await RunHostAsync([new { type = "links", urls = new[] { "https://a.test/x.zip" } }],
            (launch, token) => Task.FromResult<Stream?>(null));
        Assert.Equal("Haul didn't start. Start it and try again.", replies[0].GetProperty("error").GetString());
    }

    private static async Task<List<JsonElement>> RunHostAsync(object[] messages, Func<bool, CancellationToken, Task<Stream?>> connect)
    {
        var input = new MemoryStream();
        foreach (var message in messages)
        {
            await NativeMessaging.WriteAsync(input, Json(message), default);
        }
        input.Position = 0;
        var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await NativeHost.RunAsync(input, output, connect, timeout.Token);

        output.Position = 0;
        var replies = new List<JsonElement>();
        while (await NativeMessaging.ReadAsync(output, default) is { } reply)
        {
            replies.Add(Parse(reply));
        }
        return replies;
    }

    // ---- Telling the browsers ----

    [Fact]
    public void Registration_writes_a_manifest_per_kind_of_browser_and_points_each_browser_at_it()
    {
        using var dir = new TempDir();
        var keys = new Dictionary<string, string>();
        NativeHostRegistration.Register(@"C:\Apps\Haul\Haul.exe", dir.Path, (key, value) => keys[key] = value);

        var chromium = Path.Combine(dir.Path, NativeHostRegistration.ChromiumManifestName);
        var firefox = Path.Combine(dir.Path, NativeHostRegistration.FirefoxManifestName);
        Assert.Equal(chromium, keys[@"Software\Microsoft\Edge\NativeMessagingHosts\app.haul.bridge"]);
        Assert.Equal(chromium, keys[@"Software\Google\Chrome\NativeMessagingHosts\app.haul.bridge"]);
        Assert.Equal(firefox, keys[@"Software\Mozilla\NativeMessagingHosts\app.haul.bridge"]);

        var c = JsonDocument.Parse(File.ReadAllText(chromium)).RootElement;
        Assert.Equal("app.haul.bridge", c.GetProperty("name").GetString());
        Assert.Equal(@"C:\Apps\Haul\Haul.exe", c.GetProperty("path").GetString());
        Assert.Equal("stdio", c.GetProperty("type").GetString());
        Assert.Equal(["chrome-extension://fnbgnahigeiodhmkaemikgidcefoedhc/"], c.GetProperty("allowed_origins").EnumerateArray().Select(e => e.GetString()));

        var f = JsonDocument.Parse(File.ReadAllText(firefox)).RootElement;
        Assert.Equal(["haul-extension@haul.app"], f.GetProperty("allowed_extensions").EnumerateArray().Select(e => e.GetString()));
        Assert.False(f.TryGetProperty("allowed_origins", out _));

        // Moving Haul moves the registration with it.
        NativeHostRegistration.Register(@"D:\Portable\Haul.exe", dir.Path, (key, value) => keys[key] = value);
        Assert.Equal(@"D:\Portable\Haul.exe", JsonDocument.Parse(File.ReadAllText(firefox)).RootElement.GetProperty("path").GetString());
    }
}
