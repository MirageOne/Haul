using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>Moving Haul's data out of the folder another app called Haul installs into.</summary>
public sealed class DataFolderTests : IDisposable
{
    private readonly TempDir _dir = new();

    private string Old => DataFolder.OldPath(_dir.Path);

    private string New => DataFolder.NewPath(_dir.Path);

    public void Dispose() => _dir.Dispose();

    private void Write(string relative, string text = "x")
    {
        var path = Path.Combine(Old, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Moves_haul_s_files_and_leaves_the_other_app_s()
    {
        Write("settings.json", "mine");
        Write("accounts.json", "accounts");
        Write("downloads.json", "[]");
        Write(@"tools\yt-dlp.exe", "tool");
        Write(@"Browser\EBWebView\Cookies", "cookies");
        Write("haul.exe", "theirs");
        Write("uninstall.exe", "theirs");
        Write(@"extension\manifest.json", "theirs");

        Assert.Equal(New, DataFolder.Prepare(_dir.Path));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(New, "settings.json")));
        Assert.Equal("accounts", File.ReadAllText(Path.Combine(New, "accounts.json")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(New, "downloads.json")));
        Assert.Equal("tool", File.ReadAllText(Path.Combine(New, "tools", "yt-dlp.exe")));
        Assert.Equal("cookies", File.ReadAllText(Path.Combine(New, "Browser", "EBWebView", "Cookies")));
        Assert.Equal(["extension", "haul.exe", "uninstall.exe"],
            Directory.EnumerateFileSystemEntries(Old).Select(Path.GetFileName).Order());
        Assert.False(File.Exists(Path.Combine(New, "haul.exe")));
        Assert.False(Directory.Exists(New + ".moving"));
    }

    [Fact]
    public void A_first_start_uses_the_new_folder()
    {
        Assert.Equal(New, DataFolder.Prepare(_dir.Path));

        Assert.Empty(Directory.EnumerateFileSystemEntries(New));
        Assert.False(Directory.Exists(Old));
    }

    [Fact]
    public void Later_starts_never_overwrite_what_is_already_moved()
    {
        DataFolder.Prepare(_dir.Path);
        File.WriteAllText(Path.Combine(New, "settings.json"), "current");
        Write("settings.json", "stale");

        Assert.Equal(New, DataFolder.Prepare(_dir.Path));

        Assert.Equal("current", File.ReadAllText(Path.Combine(New, "settings.json")));
    }

    [Fact]
    public void Stays_in_the_old_folder_while_a_file_is_locked_then_moves()
    {
        Write("settings.json", "mine");
        Write("downloads.json", "[]");
        using (File.Open(Path.Combine(Old, "downloads.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(Old, DataFolder.Prepare(_dir.Path));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(Old, "settings.json")));
            Assert.False(Directory.Exists(New));
        }

        Assert.Equal(New, DataFolder.Prepare(_dir.Path));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(New, "settings.json")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(New, "downloads.json")));
    }

    [Fact]
    public void A_folder_in_use_moves_on_a_later_start()
    {
        Write("settings.json", "mine");
        Write(@"tools\ffmpeg.exe", "tool");
        using (File.Open(Path.Combine(Old, "tools", "ffmpeg.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(New, DataFolder.Prepare(_dir.Path));
            Assert.True(File.Exists(Path.Combine(New, "settings.json")));
            Assert.True(File.Exists(Path.Combine(Old, "tools", "ffmpeg.exe")));
        }

        DataFolder.Prepare(_dir.Path);
        Assert.Equal("tool", File.ReadAllText(Path.Combine(New, "tools", "ffmpeg.exe")));
    }

    [Fact]
    public void An_extension_a_browser_already_loads_stays_put()
    {
        Assert.Equal(Path.Combine(New, "BrowserExtension"), DataFolder.ExtensionPath(_dir.Path, New, "BrowserExtension"));

        Write(@"BrowserExtension\manifest.json", "{}");
        DataFolder.Prepare(_dir.Path);

        Assert.Equal(Path.Combine(Old, "BrowserExtension"), DataFolder.ExtensionPath(_dir.Path, New, "BrowserExtension"));
        Assert.True(File.Exists(Path.Combine(Old, "BrowserExtension", "manifest.json")));
    }
}
