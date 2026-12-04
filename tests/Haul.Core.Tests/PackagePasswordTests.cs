using System.Net;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class PackagePasswordTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("https://a.test/x.rar\nPassword: secret", "secret")]
    [InlineData("pw = s3cr3t! https://a.test/x.rar", "s3cr3t!")]
    [InlineData("Passwort: \"geheim\"", "geheim")]
    [InlineData("Archive password:www.example.org", "www.example.org")]
    [InlineData("<p>Download: <a href=\"https://a.test/x.rar\">x.rar</a><br>Pass: <b>abc123</b></p>", "abc123")]
    [InlineData("PWD:abc", "abc")]
    public void Finds_the_password_given_with_the_links(string text, string password) =>
        Assert.Equal(password, LinkExtractor.ExtractPasswords(text).FirstOrDefault());

    [Theory]
    [InlineData("https://a.test/x.rar")]
    [InlineData("Bypass: none, passport: 123, compass = north")]
    [InlineData("Password: https://a.test/other")]
    [InlineData("Forgot your password? Reset it here.")]
    public void Finds_no_password_where_there_is_none(string text) => Assert.Empty(LinkExtractor.ExtractPasswords(text));

    [Fact]
    public void Lists_several_passwords_once_each_in_order()
    {
        var found = LinkExtractor.ExtractPasswords("Password: one\npw: two\npassword: one");
        Assert.Equal(["one", "two"], found);
    }

    private DownloadManager NewManager(HaulSettings settings, PasswordStore passwords) => new(
        new HttpClient(new RouteHandler(request =>
        {
            var path = Path.Combine(Fixtures, Path.GetFileName(request.RequestUri!.AbsolutePath));
            return File.Exists(path)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        })),
        new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings, passwords);

    private HaulSettings NewSettings(bool extract = true) => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        ExtractArchives = extract,
        ConnectionsPerDownload = 1,
    };

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_password_given_with_the_link_extracts_without_asking_and_is_remembered()
    {
        var passwords = new PasswordStore(Path.Combine(_dir.Path, "passwords.dat"));
        passwords.Add("wrong guess");
        await using var manager = NewManager(NewSettings(), passwords);

        var item = manager.Add([new DownloadRequest("https://files.test/locked.7z") { Password = "secret" }])[0];
        await Until(() => item.Extraction is ExtractState.Extracted or ExtractState.NeedsPassword or ExtractState.Failed, "extraction");

        Assert.Equal(ExtractState.Extracted, item.Extraction);
        Assert.Equal(["secret", "wrong guess"], passwords.Passwords);
    }

    [Fact]
    public async Task Setting_a_password_later_extracts_an_archive_that_was_waiting_for_one()
    {
        await using var manager = NewManager(NewSettings(), new PasswordStore(null));
        var item = manager.Add([new DownloadRequest("https://files.test/locked.7z")])[0];
        await Until(() => item.Extraction == ExtractState.NeedsPassword, "the password prompt");

        manager.SetPassword([item], "secret");
        await Until(() => item.Extraction is ExtractState.Extracted or ExtractState.Failed, "extraction");

        Assert.Equal(ExtractState.Extracted, item.Extraction);
        Assert.Equal("secret", item.Password);
    }

    [Fact]
    public async Task The_password_is_saved_encrypted_and_survives_a_restart()
    {
        var settings = NewSettings(extract: false);
        await using (var manager = NewManager(settings, new PasswordStore(null)))
        {
            var item = manager.Add([new DownloadRequest("https://files.test/locked.7z") { Password = "hunter2-secret", Start = false }])[0];
            manager.Save();
        }

        var json = File.ReadAllText(Path.Combine(_dir.Path, "downloads.json"));
        Assert.DoesNotContain("hunter2-secret", json);
        Assert.Contains("\"Password\"", json);

        await using var reloaded = NewManager(settings, new PasswordStore(null));
        reloaded.Load();
        Assert.Equal("hunter2-secret", Assert.Single(reloaded.Items).Password);

        reloaded.SetPassword(reloaded.Items, "");
        Assert.Null(reloaded.Items[0].Password);
    }
}
