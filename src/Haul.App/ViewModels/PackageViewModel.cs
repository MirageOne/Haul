using CommunityToolkit.Mvvm.ComponentModel;
using Haul.Core.Downloads;
using Haul.Core.Util;

namespace Haul.ViewModels;

/// <summary>The header row of a package: a name, the combined progress of its downloads, and a fold toggle.</summary>
public sealed partial class PackageViewModel(string key) : ObservableObject
{
    public string Key { get; } = key;

    /// <summary>All of the package's downloads, whether or not the filter shows them.</summary>
    public IReadOnlyList<DownloadItemViewModel> Rows { get; private set; } = [];

    public IEnumerable<DownloadItem> Items => Rows.Select(r => r.Item);

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronGlyph))]
    public partial bool IsExpanded { get; set; } = true;

    public string ChevronGlyph => IsExpanded ? "" : "";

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
    public partial bool NeedsPassword { get; set; }

    [ObservableProperty]
    public partial string SizeText { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string SpeedText { get; set; } = "";

    [ObservableProperty]
    public partial string Detail { get; set; } = "";

    /// <summary>The folder the package's downloads are in (the first one's, if they differ).</summary>
    public string Directory => Rows.Count > 0 ? Rows[0].Item.Directory : "";

    public void SetRows(IReadOnlyList<DownloadItemViewModel> rows) => Rows = rows;

    public void Refresh()
    {
        var items = Rows.Select(r => r.Item).ToList();
        var count = items.Count;
        var done = items.Count(i => i.Status == DownloadStatus.Completed);
        var active = items.Count(i => i.Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying);
        var queued = items.Count(i => i.Status == DownloadStatus.Queued);
        var paused = items.Count(i => i.Status == DownloadStatus.Paused);
        var failed = items.Count(i => i.Status == DownloadStatus.Failed);
        var extracting = items.Where(i => i.Status == DownloadStatus.Completed && i.Extraction == ExtractState.Extracting).ToList();
        var needsPassword = items.Any(i => i.Status == DownloadStatus.Completed && i.Extraction == ExtractState.NeedsPassword);
        var checking = items.Where(i => i.Status == DownloadStatus.Completed && i.Verification == VerifyState.Checking).ToList();
        var damaged = items.Count(i => i.Status == DownloadStatus.Completed && i.Verification == VerifyState.Failed);

        long total = 0, received = 0;
        var sizeKnown = true;
        foreach (var item in items)
        {
            var got = item.ReceivedBytes;
            if (item.Status == DownloadStatus.Completed)
            {
                var size = Math.Max(item.TotalBytes, got);
                total += size;
                received += size;
            }
            else if (item.TotalBytes > 0)
            {
                total += item.TotalBytes;
                received += got;
            }
            else
            {
                sizeKnown = false;
                received += got;
            }
        }

        var speed = items.Sum(i => i.BytesPerSecond);
        var allDone = done == count;

        NeedsPassword = needsPassword;
        CanPause = active + queued > 0;
        CanResume = paused + failed > 0;
        ShowProgress = !allDone || extracting.Count > 0 || checking.Count > 0;
        IsPaused = active == 0 && (paused > 0 || queued > 0) && extracting.Count == 0;
        IsError = active == 0 && (failed > 0 || damaged > 0);

        if (checking.Count > 0 && allDone && extracting.Count == 0)
        {
            var p = checking.Max(i => i.VerifyProgress);
            IsIndeterminate = p <= 0;
            Percent = p * 100;
        }
        else if (extracting.Count > 0 && allDone)
        {
            var p = extracting.Max(i => i.ExtractProgress);
            IsIndeterminate = p <= 0;
            Percent = p * 100;
        }
        else
        {
            IsIndeterminate = active > 0 && (!sizeKnown || total == 0);
            Percent = total > 0 ? 100.0 * received / total : allDone ? 100 : 0;
        }

        SpeedText = active > 0 && speed > 0 ? FileNames.FormatSpeed(speed) : "";

        var files = $"{count} files";
        SizeText = allDone
            ? $"{files} · {FileNames.FormatBytes(total)}"
            : sizeKnown && total > 0
                ? $"{done} of {files} · {FileNames.FormatBytes(received)} of {FileNames.FormatBytes(total)}"
                : $"{done} of {files} · {FileNames.FormatBytes(received)}";

        StatusText =
            active > 0 ? (sizeKnown && speed > 1 && total > received
                ? $"{FileNames.FormatDuration(TimeSpan.FromSeconds((total - received) / speed))} left"
                : "Downloading")
            : extracting.Count > 0 ? (extracting.Max(i => i.ExtractProgress) is var e and > 0 ? $"Extracting {e:P0}" : "Extracting…")
            : checking.Count > 0 ? "Checking files…"
            : damaged > 0 ? (damaged == 1 ? "1 damaged" : $"{damaged} damaged")
            : needsPassword ? "Needs password"
            : failed > 0 ? $"{failed} failed"
            : queued > 0 ? "Waiting"
            : paused > 0 ? "Paused"
            : items.Any(i => i.Extraction == ExtractState.Failed) ? "Couldn't extract"
            : items.Any(i => i.Extraction == ExtractState.Extracted) ? "Extracted"
            : "Done";

        Detail = Path.GetFileName(Directory.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } folder ? folder : Directory;
    }
}
