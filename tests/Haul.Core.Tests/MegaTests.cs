using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Plugins;
using Haul.Core.Plugins.Mega;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>The crypto checked against direct transcriptions of MEGA's algorithms, then whole downloads from a fake MEGA.</summary>
public sealed class MegaTests : IDisposable
{
    private static readonly Uri Api = new("https://api.mega.test/cs");

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---- Links ----

    [Theory]
    [InlineData("https://mega.nz/file/AbCd1234#0123456789abcdefghijABCDEFGHIJ0123456789xyz", MegaLinkKind.File, "AbCd1234", "0123456789abcdefghijABCDEFGHIJ0123456789xyz", null, false)]
    [InlineData("https://mega.nz/embed/AbCd1234#0123456789abcdefghijABCDEFGHIJ0123456789xyz", MegaLinkKind.File, "AbCd1234", "0123456789abcdefghijABCDEFGHIJ0123456789xyz", null, false)]
    [InlineData("https://mega.co.nz/#!AbCd1234!0123456789abcdefghijABCDEFGHIJ0123456789xyz", MegaLinkKind.File, "AbCd1234", "0123456789abcdefghijABCDEFGHIJ0123456789xyz", null, false)]
    [InlineData("https://mega.nz/folder/Fold1234#0123456789abcdefghij_-", MegaLinkKind.Folder, "Fold1234", "0123456789abcdefghij_-", null, false)]
    [InlineData("https://mega.nz/folder/Fold1234#0123456789abcdefghij_-/file/Node5678", MegaLinkKind.Folder, "Fold1234", "0123456789abcdefghij_-", "Node5678", false)]
    [InlineData("https://www.mega.nz/folder/Fold1234#0123456789abcdefghij_-/folder/Node5678", MegaLinkKind.Folder, "Fold1234", "0123456789abcdefghij_-", "Node5678", true)]
    [InlineData("https://mega.nz/#F!Fold1234!0123456789abcdefghij_-", MegaLinkKind.Folder, "Fold1234", "0123456789abcdefghij_-", null, false)]
    [InlineData("https://mega.nz/#F!Fold1234!0123456789abcdefghij_-!Node5678", MegaLinkKind.Folder, "Fold1234", "0123456789abcdefghij_-", "Node5678", true)]
    public void Links_are_understood(string url, MegaLinkKind kind, string handle, string key, string? node, bool nodeIsFolder)
    {
        var link = MegaLink.Parse(new Uri(url));
        Assert.Equal(new MegaLink(kind, handle, key, node, nodeIsFolder), link);
        Assert.Equal(link, MegaLink.Parse(link!.ToUri()));
    }

    [Theory]
    [InlineData("https://example.com/file/AbCd1234#0123456789abcdefghijABCDEFGHIJ0123456789xyz")]
    [InlineData("https://mega.nz/file/AbCd1234")]
    [InlineData("https://mega.nz/file/AbCd1234#short")]
    [InlineData("https://mega.nz/file/Ab<d1234#0123456789abcdefghijABCDEFGHIJ0123456789xyz")]
    [InlineData("https://mega.nz/")]
    [InlineData("https://mega.nz/pro")]
    public void Other_links_are_left_alone(string url) =>
        Assert.Null(MegaLink.Parse(new Uri(url)));

    // ---- Crypto ----

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(131072)]
    [InlineData(131073)]
    [InlineData(393216)]
    [InlineData(4718592)]
    [InlineData(4718593)]
    [InlineData(5242880)]
    [InlineData(12345678)]
    public void Mac_chunks_follow_megas_layout(long size) =>
        Assert.Equal(ReferenceChunks(size), MegaCrypto.Chunks(size).ToList());

    [Fact]
    public void Any_piece_decrypts_on_its_own()
    {
        var key = NewKey(out var plain, 300_007);
        var cipher = ReferenceCtr(plain, key);
        var decoder = new MegaCtrDecoder(key);

        var random = new Random(7);
        var output = (byte[])cipher.Clone();
        var offset = 0;
        var pieces = new List<(int Offset, int Length)>();
        while (offset < output.Length)
        {
            var length = Math.Min(random.Next(1, 70_000), output.Length - offset);
            pieces.Add((offset, length));
            offset += length;
        }
        foreach (var (start, length) in pieces.OrderBy(_ => random.Next()))
        {
            decoder.Decode(start, output.AsSpan(start, length));
        }

        Assert.Equal(plain, output);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(131072)]
    [InlineData(600_000)]
    [InlineData(2_500_001)]
    public async Task The_mac_matches_a_direct_transcription(int size)
    {
        var key = NewKey(out var plain, size);
        var mac = await MegaCrypto.ComputeMacAsync(new MemoryStream(plain), plain.Length, key);
        Assert.Equal(ReferenceMac(plain, key.AesKey, key.Nonce), mac);
        Assert.Equal(key.MetaMac, mac);
    }

    [Fact]
    public void Names_round_trip_and_a_wrong_key_gives_nothing()
    {
        var key = RandomNumberGenerator.GetBytes(16);
        var attributes = MegaCrypto.EncryptName("Ünïcode & \"quotes\".mp4", key);
        Assert.Equal("Ünïcode & \"quotes\".mp4", MegaCrypto.DecryptName(attributes, key));
        Assert.Null(MegaCrypto.DecryptName(attributes, RandomNumberGenerator.GetBytes(16)));
        Assert.Null(MegaCrypto.DecryptName("not*base64", key));
    }

    // ---- Through a fake MEGA ----

    [Fact]
    public async Task A_file_link_downloads_decrypted_over_several_connections_and_passes_megas_check()
    {
        var mega = new FakeMega();
        var file = mega.AddFile("PubFile1", "Holiday video.mp4", 2_500_001);
        file.Server.CutAfterBytes = 40_000;
        file.Server.Failures = 2;
        var http = new HttpClient(mega);

        var resolved = await new MegaPlugin(Api).ResolveAsync(file.Link, new PluginContext(http), CancellationToken.None);
        var only = Assert.Single(resolved);
        Assert.Equal("Holiday video.mp4", only.FileName);
        Assert.Equal(2_500_001, only.Size);
        Assert.Equal(file.Link, only.Url);

        var probe = await LinkProbe.ProbeAsync(http, file.Link, CancellationToken.None, [new MegaSource(Api)]);
        Assert.Equal(("Holiday video.mp4", 2_500_001L, true), (probe.FileName, probe.Size, probe.SupportsRanges));
        Assert.Equal(file.Link, probe.FinalUri);

        var item = NewItem(file.Link, "Holiday video.mp4");
        await Downloader(http).RunAsync(item, Fast, CancellationToken.None);

        Assert.Equal(file.Plain, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal(VerifyState.Passed, item.Verification);
        Assert.Equal("Matches MEGA's checksum", item.VerifyMessage);
        Assert.True(file.Server.MaxParallel > 1, $"expected parallel connections, saw {file.Server.MaxParallel}");

        // The key in the link never goes over the network.
        var key = MegaLink.Parse(file.Link)!.Key;
        Assert.DoesNotContain(mega.Sent, s => s.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_damaged_download_fails_megas_check()
    {
        var mega = new FakeMega();
        var file = mega.AddFile("PubFile2", "data.bin", 700_000);
        file.Server.Content[123_456] ^= 0x01;
        var item = NewItem(file.Link, "data.bin");

        var error = await Assert.ThrowsAsync<PermanentDownloadException>(() => Downloader(new HttpClient(mega)).RunAsync(item, Fast, CancellationToken.None));
        Assert.Contains("MEGA's checksum", error.Message);
        Assert.Equal(VerifyState.Failed, item.Verification);
        Assert.False(File.Exists(item.FullPath));
    }

    [Fact]
    public async Task A_folder_becomes_its_files_in_their_subfolders()
    {
        var mega = new FakeMega();
        var folder = mega.AddFolder("Shared12", "Holiday");
        var day = folder.AddFolder("DayOne12", "Day 1", folder.RootHandle);
        var beach = folder.AddFile("Beach123", "beach.jpg", 300_000, day);
        var notes = folder.AddFile("Notes123", "notes.txt", 5_000, folder.RootHandle);
        folder.AddUnreadable("Broken12", folder.RootHandle);
        var http = new HttpClient(mega);
        var plugin = new MegaPlugin(Api);

        var links = await plugin.ResolveAsync(folder.Link, new PluginContext(http), CancellationToken.None);
        Assert.Equal(2, links.Count);
        var first = links.Single(l => l.FileName == "notes.txt");
        var second = links.Single(l => l.FileName == "beach.jpg");
        Assert.Equal(("Holiday", null, 5_000L), (first.Package, first.Folder, first.Size));
        Assert.Equal(("Holiday", "Day 1", 300_000L), (second.Package, second.Folder, second.Size));
        Assert.Equal(new MegaLink(MegaLinkKind.Folder, "Shared12", folder.Key, "Beach123"), MegaLink.Parse(second.Url));

        // Just a subfolder, or just one file of the folder.
        var sub = new MegaLink(MegaLinkKind.Folder, "Shared12", folder.Key, "DayOne12", NodeIsFolder: true).ToUri();
        var subLinks = await plugin.ResolveAsync(sub, new PluginContext(http), CancellationToken.None);
        Assert.Equal(("beach.jpg", "Day 1", (string?)null), (subLinks.Single().FileName, subLinks.Single().Package, subLinks.Single().Folder));
        var one = await plugin.ResolveAsync(second.Url, new PluginContext(http), CancellationToken.None);
        Assert.Equal("beach.jpg", one.Single().FileName);

        var item = NewItem(second.Url, "beach.jpg");
        await Downloader(http).RunAsync(item, Fast, CancellationToken.None);
        Assert.Equal(beach.Plain, await File.ReadAllBytesAsync(item.FullPath));
        Assert.Equal(VerifyState.Passed, item.Verification);
        Assert.NotNull(notes);
    }

    [Fact]
    public async Task Megas_errors_become_plain_messages()
    {
        var mega = new FakeMega();
        var file = mega.AddFile("PubFile3", "a.bin", 1000);
        var http = new HttpClient(mega);
        var plugin = new MegaPlugin(Api);

        mega.Script.Enqueue("[-9]");
        var gone = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(file.Link, new PluginContext(http), CancellationToken.None));
        Assert.Contains("no longer exists", gone.Message);

        var wrongKey = new MegaLink(MegaLinkKind.File, "PubFile3", MegaCrypto.ToBase64Url(RandomNumberGenerator.GetBytes(32))).ToUri();
        var wrong = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(wrongKey, new PluginContext(http), CancellationToken.None));
        Assert.Contains("doesn't open", wrong.Message);

        var shortKey = new Uri("https://mega.nz/file/PubFile3#" + MegaCrypto.ToBase64Url(RandomNumberGenerator.GetBytes(20)));
        var incomplete = await Assert.ThrowsAsync<PluginException>(() => plugin.ResolveAsync(shortKey, new PluginContext(http), CancellationToken.None));
        Assert.Contains("incomplete", incomplete.Message);

        // "Try again" is retried; the quota is reported, not retried.
        var client = new MegaClient(http, Api) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        mega.Script.Enqueue("-3");
        mega.Script.Enqueue("[-3]");
        Assert.Equal("a.bin", (await client.GetFileAsync(MegaLink.Parse(file.Link)!, false, CancellationToken.None)).Name);
        mega.Script.Enqueue("[-17]");
        var quota = await Assert.ThrowsAsync<SourceException>(() => client.GetFileAsync(MegaLink.Parse(file.Link)!, true, CancellationToken.None));
        Assert.True(quota.Permanent);
        Assert.Contains("quota", quota.Message);

        // The download server's own "quota used up" (509) isn't retried either.
        file.Server.ForcedStatus = (HttpStatusCode)509;
        var refused = await Assert.ThrowsAsync<PermanentDownloadException>(() => Downloader(http).RunAsync(NewItem(file.Link, "a.bin"), Fast, CancellationToken.None));
        Assert.Contains("quota", refused.Message);
    }

    [Fact]
    public void Subfolders_stay_inside_the_download_folder()
    {
        var settings = new HaulSettings { DownloadDirectory = _dir.Path, SubfolderPerPackage = true };
        var manager = new DownloadManager(new HttpClient(new FakeMega()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);
        var item = manager.Add([new DownloadRequest("https://mega.nz/folder/Shared12#0123456789abcdefghij_-/file/Beach123")
        {
            FileName = "beach.jpg",
            Package = "Holiday",
            Subfolder = "Day 1/../..\\x/ . /",
            Start = false,
        }]).Single();
        Assert.Equal(Path.Combine(_dir.Path, "Holiday", "Day 1", "x"), item.Directory);
    }

    // ---- Helpers ----

    private static readonly DownloadOptions Fast = new() { MaxConnections = 4, MinSegmentSize = 64 * 1024, RetriesPerConnection = 3 };

    private static SegmentedDownloader Downloader(HttpClient http) => new(http, new BandwidthLimiter(), [new MegaSource(Api)]);

    private DownloadItem NewItem(Uri link, string name) => new() { Url = link.AbsoluteUri, FileName = name, Directory = _dir.Path };

    /// <summary>A file key for random contents, its MAC worked out the reference way.</summary>
    private static MegaFileKey NewKey(out byte[] plain, int size)
    {
        plain = RandomNumberGenerator.GetBytes(size);
        var aesKey = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(8);
        var raw = new byte[32];
        nonce.CopyTo(raw, 16);
        ReferenceMac(plain, aesKey, nonce).CopyTo(raw, 24);
        for (var i = 0; i < 16; i++)
        {
            raw[i] = (byte)(aesKey[i] ^ raw[i + 16]);
        }
        return new MegaFileKey(raw);
    }

    /// <summary>MEGA's getChunks(), line for line.</summary>
    private static List<(long, int)> ReferenceChunks(long size)
    {
        var chunks = new SortedDictionary<long, long>();
        long p = 0, pp = 0;
        for (var i = 1; i <= 8 && p < size - (i * 0x20000L); i++)
        {
            chunks[p] = i * 0x20000L;
            pp = p;
            p += chunks[p];
        }
        while (p < size)
        {
            chunks[p] = 0x100000;
            pp = p;
            p += 0x100000;
        }
        chunks[pp] = size - pp;
        return [.. chunks.Select(c => (c.Key, (int)c.Value))];
    }

    /// <summary>AES-CTR one block at a time: the nonce, then the block number.</summary>
    private static byte[] ReferenceCtr(byte[] data, MegaFileKey key)
    {
        using var aes = Aes.Create();
        aes.Key = key.AesKey;
        var output = new byte[data.Length];
        for (long block = 0; block * 16 < data.Length; block++)
        {
            var counter = new byte[16];
            key.Nonce.CopyTo(counter, 0);
            for (var i = 0; i < 8; i++)
            {
                counter[15 - i] = (byte)(block >> (8 * i));
            }
            var stream = aes.EncryptEcb(counter, PaddingMode.None);
            for (var i = 0; i < 16 && (block * 16) + i < data.Length; i++)
            {
                output[(block * 16) + i] = (byte)(data[(block * 16) + i] ^ stream[i]);
            }
        }
        return output;
    }

    /// <summary>MEGA's MAC one block at a time, as its web client works it out.</summary>
    private static byte[] ReferenceMac(byte[] data, byte[] aesKey, byte[] nonce)
    {
        using var aes = Aes.Create();
        aes.Key = aesKey;
        var accumulated = new byte[16];
        foreach (var (start, length) in ReferenceChunks(data.Length))
        {
            var mac = new byte[16];
            nonce.CopyTo(mac, 0);
            nonce.CopyTo(mac, 8);
            for (var offset = 0; offset < length; offset += 16)
            {
                for (var i = 0; i < 16 && offset + i < length; i++)
                {
                    mac[i] ^= data[start + offset + i];
                }
                mac = aes.EncryptEcb(mac, PaddingMode.None);
            }
            for (var i = 0; i < 16; i++)
            {
                accumulated[i] ^= mac[i];
            }
            accumulated = aes.EncryptEcb(accumulated, PaddingMode.None);
        }
        var result = new byte[8];
        for (var i = 0; i < 4; i++)
        {
            result[i] = (byte)(accumulated[i] ^ accumulated[i + 4]);
            result[i + 4] = (byte)(accumulated[i + 8] ^ accumulated[i + 12]);
        }
        return result;
    }

    internal sealed record FakeFile(string Handle, string Name, byte[] Plain, MegaFileKey Key, FakeServer Server, Uri Link);

    /// <summary>MEGA's API and download servers, in memory, holding files encrypted the way MEGA does.</summary>
    internal sealed class FakeMega : HttpMessageHandler
    {
        private readonly Dictionary<string, FakeFile> _public = [];
        private readonly Dictionary<string, FakeFolder> _folders = [];
        private readonly Dictionary<string, FakeServer> _downloads = [];

        /// <summary>Answers to give instead, in order.</summary>
        public ConcurrentQueue<string> Script { get; } = new();

        /// <summary>Every API request's address and body.</summary>
        public ConcurrentBag<string> Sent { get; } = [];

        public FakeFile AddFile(string handle, string name, int size)
        {
            var file = MakeFile(handle, name, size);
            _public[handle] = file;
            return file;
        }

        public FakeFolder AddFolder(string handle, string name)
        {
            var folder = new FakeFolder(this, handle, name);
            _folders[handle] = folder;
            return folder;
        }

        internal FakeFile MakeFile(string handle, string name, int size)
        {
            var key = NewKey(out var plain, size);
            var server = new FakeServer(ReferenceCtr(plain, key));
            _downloads[handle] = server;
            var link = new MegaLink(MegaLinkKind.File, handle, MegaCrypto.ToBase64Url(key.Raw)).ToUri();
            return new FakeFile(handle, name, plain, key, server, link);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "dl.mega.test")
            {
                var server = _downloads[uri.AbsolutePath.Split('/')[^1]];
                return await new HttpMessageInvoker(server, disposeHandler: false).SendAsync(request, cancellationToken);
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Sent.Add(uri.AbsoluteUri + " " + body);
            if (Script.TryDequeue(out var scripted))
            {
                return Json(scripted);
            }

            var command = JsonNode.Parse(body)![0]!;
            var folderHandle = System.Web.HttpUtility.ParseQueryString(uri.Query)["n"];
            var action = (string)command["a"]!;
            if (action == "f" && folderHandle is not null && _folders.TryGetValue(folderHandle, out var folder))
            {
                return Json(new JsonArray(new JsonObject { ["f"] = folder.Listing() }).ToJsonString());
            }

            if (action == "g")
            {
                var wantsUrl = command["g"] is not null;
                FakeFile? file = null;
                byte[]? aesKey = null;
                if (command["p"] is { } p && _public.TryGetValue((string)p!, out var pub))
                {
                    file = pub;
                    aesKey = pub.Key.AesKey;
                }
                else if (command["n"] is { } n && folderHandle is not null && _folders.TryGetValue(folderHandle, out var inFolder)
                    && inFolder.Files.TryGetValue((string)n!, out var child))
                {
                    file = child;
                    aesKey = child.Key.AesKey;
                }

                if (file is null)
                {
                    return Json("[-9]");
                }
                var answer = new JsonObject { ["s"] = file.Plain.Length, ["at"] = MegaCrypto.EncryptName(file.Name, aesKey!) };
                if (wantsUrl)
                {
                    answer["g"] = $"https://dl.mega.test/dl/{file.Handle}";
                }
                return Json(new JsonArray(answer).ToJsonString());
            }

            return Json("[-2]");
        }

        private static HttpResponseMessage Json(string text) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    internal sealed class FakeFolder
    {
        private readonly FakeMega _mega;
        private readonly byte[] _shareKey = RandomNumberGenerator.GetBytes(16);
        private readonly List<JsonObject> _nodes = [];

        public FakeFolder(FakeMega mega, string handle, string name)
        {
            _mega = mega;
            Handle = handle;
            RootHandle = "Root" + handle[..4];
            AddFolder(RootHandle, name, "OwnerXYZ");
        }

        public string Handle { get; }

        public string RootHandle { get; }

        public string Key => MegaCrypto.ToBase64Url(_shareKey);

        public Uri Link => new MegaLink(MegaLinkKind.Folder, Handle, Key).ToUri();

        public Dictionary<string, FakeFile> Files { get; } = [];

        public JsonArray Listing() => [.. _nodes.Select(n => (JsonNode)n.DeepClone())];

        public string AddFolder(string handle, string name, string parent)
        {
            var key = RandomNumberGenerator.GetBytes(16);
            _nodes.Add(new JsonObject
            {
                ["h"] = handle,
                ["p"] = parent,
                ["t"] = 1,
                ["a"] = MegaCrypto.EncryptName(name, key),
                ["k"] = $"{RootHandle}:{MegaCrypto.ToBase64Url(MegaCrypto.EncryptKey(key, _shareKey))}",
            });
            return handle;
        }

        public FakeFile AddFile(string handle, string name, int size, string parent)
        {
            var file = _mega.MakeFile(handle, name, size);
            Files[handle] = file;
            _nodes.Add(new JsonObject
            {
                ["h"] = handle,
                ["p"] = parent,
                ["t"] = 0,
                ["s"] = size,
                ["a"] = MegaCrypto.EncryptName(name, file.Key.AesKey),
                ["k"] = $"OtherUsr:{MegaCrypto.ToBase64Url(RandomNumberGenerator.GetBytes(32))}/{RootHandle}:{MegaCrypto.ToBase64Url(MegaCrypto.EncryptKey(file.Key.Raw, _shareKey))}",
            });
            return file;
        }

        /// <summary>A file whose key doesn't open with the share's key.</summary>
        public void AddUnreadable(string handle, string parent) => _nodes.Add(new JsonObject
        {
            ["h"] = handle,
            ["p"] = parent,
            ["t"] = 0,
            ["s"] = 10,
            ["a"] = MegaCrypto.EncryptName("secret.txt", RandomNumberGenerator.GetBytes(16)),
            ["k"] = $"{RootHandle}:{MegaCrypto.ToBase64Url(RandomNumberGenerator.GetBytes(32))}",
        });
    }
}
