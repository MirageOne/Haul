namespace Haul.Core.Downloads;

/// <summary>
/// Runs downloads that a helper program does instead of Haul's own downloader, e.g. videos through yt-dlp
/// (<see cref="DownloadItem.Handler"/> says which). It reports progress into the item like the downloader does.
/// </summary>
public interface IDownloadRunner
{
    bool CanRun(DownloadItem item);

    /// <summary>Downloads the item into its folder, resuming what an earlier run left. Cancelling stops it.</summary>
    Task RunAsync(DownloadItem item, DownloadOptions options, CancellationToken cancellationToken);

    /// <summary>Deletes what an unfinished run left behind.</summary>
    void DeletePartial(DownloadItem item);
}
