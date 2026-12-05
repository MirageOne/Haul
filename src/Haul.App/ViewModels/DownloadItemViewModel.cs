using CommunityToolkit.Mvvm.ComponentModel;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Util;

namespace Haul.ViewModels;

/// <summary>One row of the downloads list. <see cref="Refresh"/> copies the engine's state.</summary>
public sealed partial class DownloadItemViewModel : ObservableObject
{
    public DownloadItemViewModel(DownloadItem item)
    {
        Item = item;
        Glyph = GlyphFor(item.FileName);
        Refresh();
    }

    public DownloadItem Item { get; }

    public string Glyph { get; private set; }

    /// <summary>The site it downloads from; changes when it moves on to a mirror.</summary>
    public string Host { get; private set; } = "";

    [ObservableProperty]
    public partial string FileName { get; set; } = "";

    [ObservableProperty]
    public partial double Percent { get; set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial bool IsError { get; set; }

    [ObservableProperty]
    public partial bool ShowProgress { get; set; }

    [ObservableProperty]
    public partial bool CanPause { get; set; }

    [ObservableProperty]
    public partial bool CanResume { get; set; }

    [ObservableProperty]
    public partial bool IsCompleted { get; set; }

    [ObservableProperty]
    public partial bool NeedsPassword { get; set; }

    /// <summary>Finished, but doesn't match its checksum.</summary>
    [ObservableProperty]
    public partial bool IsDamaged { get; set; }

    /// <summary>Shown inside a package, indented under its header.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Indent))]
    public partial bool IsChild { get; set; }

    public Microsoft.UI.Xaml.Thickness Indent => IsChild ? new(28, 0, 0, 0) : new(0);

    // The detail line leaves out the package name inside a package.
    partial void OnIsChildChanged(bool value) => Refresh();

    [ObservableProperty]
    public partial string SizeText { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string SpeedText { get; set; } = "";

    [ObservableProperty]
    public partial string Detail { get; set; } = "";

    public DownloadStatus Status => Item.Status;

    /// <summary>What "Open" opens: the extracted result once the archive itself is gone.</summary>
    public string OpenPath => Item.Extraction == ExtractState.Extracted && Item.ExtractedTo is { } output && !File.Exists(Item.FullPath)
        ? output
        : Item.FullPath;

    public void Refresh()
    {
        var item = Item;
        var status = item.Status;
        var received = item.ReceivedBytes;
        var progress = item.Progress;

        if (FileName != item.FileName)
        {
            FileName = item.FileName;
            Glyph = GlyphFor(item.FileName);
            OnPropertyChanged(nameof(Glyph));
        }

        var extraction = status == DownloadStatus.Completed ? item.Extraction : ExtractState.None;
        var extracting = extraction == ExtractState.Extracting;
        var verification = status == DownloadStatus.Completed ? item.Verification : VerifyState.None;
        var checking = verification == VerifyState.Checking;
        var damaged = verification == VerifyState.Failed;
        var conversion = status == DownloadStatus.Completed ? item.Conversion : ConvertState.None;
        var converting = conversion == ConvertState.Converting;

        IsCompleted = status == DownloadStatus.Completed;
        ShowProgress = !IsCompleted || extracting || checking || converting;
        IsDamaged = damaged;
        NeedsPassword = extraction == ExtractState.NeedsPassword;
        IsPaused = status is DownloadStatus.Paused or DownloadStatus.Queued;
        IsError = status == DownloadStatus.Failed || damaged;
        IsIndeterminate = status is DownloadStatus.Connecting or DownloadStatus.Verifying or DownloadStatus.Extracting
            || (status == DownloadStatus.Downloading && progress is null);
        Percent = (progress ?? 0) * 100;
        if (extracting)
        {
            IsIndeterminate = item.ExtractProgress <= 0;
            Percent = item.ExtractProgress * 100;
        }
        if (checking)
        {
            IsIndeterminate = item.VerifyProgress <= 0;
            Percent = item.VerifyProgress * 100;
        }
        if (converting)
        {
            IsIndeterminate = item.ConvertProgress <= 0;
            Percent = item.ConvertProgress * 100;
        }
        CanPause = status is DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading;
        CanResume = status is DownloadStatus.Paused or DownloadStatus.Failed;

        SizeText = status == DownloadStatus.Completed || item.TotalBytes < 0
            ? FileNames.FormatBytes(status == DownloadStatus.Completed ? Math.Max(item.TotalBytes, received) : received)
            : $"{FileNames.FormatBytes(received)} of {FileNames.FormatBytes(item.TotalBytes)}";

        SpeedText = status == DownloadStatus.Downloading ? FileNames.FormatSpeed(item.BytesPerSecond) : "";

        StatusText = status switch
        {
            DownloadStatus.Queued => Services.AppServices.Downloads.IsHeld ? "On hold" : "Waiting",
            DownloadStatus.Connecting => "Connecting…",
            DownloadStatus.Downloading => item.Remaining is { } left ? $"{FileNames.FormatDuration(left)} left" : "Downloading",
            DownloadStatus.Paused => "Paused",
            DownloadStatus.Verifying => "Checking file…",
            DownloadStatus.Extracting => "Extracting…",
            DownloadStatus.Completed when checking => item.VerifyProgress > 0 ? $"Checking {item.VerifyProgress:P0}" : "Checking file…",
            DownloadStatus.Completed when damaged => "Damaged",
            DownloadStatus.Completed when converting => item.ConvertMessage is { } waiting ? waiting
                : item.ConvertProgress > 0 ? $"Converting {item.ConvertProgress:P0}" : "Converting…",
            DownloadStatus.Completed when extraction == ExtractState.None && conversion == ConvertState.Failed => "Couldn't convert",
            DownloadStatus.Completed when extraction == ExtractState.None && conversion == ConvertState.Converted => "Converted",
            DownloadStatus.Completed => extraction switch
            {
                ExtractState.Waiting => "Waiting for parts",
                ExtractState.Extracting => item.ExtractProgress > 0 ? $"Extracting {item.ExtractProgress:P0}" : "Extracting…",
                ExtractState.Extracted => "Extracted",
                ExtractState.NeedsPassword => "Needs password",
                ExtractState.Failed => "Couldn't extract",
                _ => item.CompletedAt?.ToLocalTime().ToString("g") ?? "Done",
            },
            DownloadStatus.Failed => "Failed",
            _ => "",
        };

        Host = Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) ? uri.Host : "";
        var connections = status == DownloadStatus.Downloading && item.ActiveConnections > 1
            ? $" · {item.ActiveConnections} connections" : "";
        if (item.SpeedLimitKBps is { } limit && status != DownloadStatus.Completed)
        {
            connections += $" · max {FileNames.FormatSpeed(limit * 1024.0)}";
        }
        var mirrors = item.Mirrors.Count;
        if (mirrors > 0 && status != DownloadStatus.Completed)
        {
            connections += $" · {mirrors} mirror{(mirrors == 1 ? "" : "s")}";
        }
        Detail = status == DownloadStatus.Failed && item.Error is not null
            ? item.Error
            : damaged && item.VerifyMessage is not null
                ? item.VerifyMessage
            : extraction is ExtractState.Waiting or ExtractState.NeedsPassword or ExtractState.Failed && item.ExtractMessage is not null
                ? item.ExtractMessage!
            : extraction == ExtractState.Extracted && item.ExtractedTo is not null
                ? "Extracted to " + Path.GetFileName(item.ExtractedTo)
            : conversion == ConvertState.Failed && item.ConvertMessage is not null
                ? item.ConvertMessage
            : conversion == ConvertState.Converted && item.ConvertedTo is not null && item.ConvertedTo != item.FullPath
                ? "Converted to " + Path.GetFileName(item.ConvertedTo)
            : conversion == ConvertState.Converted && item.ConvertMessage is not null
                ? item.ConvertMessage
            : (IsChild || string.IsNullOrEmpty(item.Package) || item.Package == Path.GetFileNameWithoutExtension(item.FileName)
                ? Host + connections
                : $"{item.Package} · {Host}{connections}")
              + (verification == VerifyState.Passed && item.VerifyMessage is not null ? " · ✓ " + item.VerifyMessage : "");
    }

    public static string GlyphFor(string fileName)
    {
        if (ArchiveNames.Parse(fileName) is not null)
        {
            return "\uE7B8";
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".zip" or ".rar" or ".7z" or ".gz" or ".tgz" or ".tar" or ".xz" or ".bz2" or ".iso" => "",
            ".mp4" or ".mkv" or ".webm" or ".avi" or ".mov" or ".wmv" or ".m4v" => "",
            ".mp3" or ".flac" or ".wav" or ".ogg" or ".m4a" or ".aac" or ".opus" => "",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".svg" or ".heic" => "",
            ".exe" or ".msi" or ".msix" or ".appx" or ".bat" or ".cmd" => "",
            ".pdf" or ".doc" or ".docx" or ".txt" or ".md" or ".epub" or ".xlsx" or ".pptx" => "",
            _ => "",
        };
    }
}
