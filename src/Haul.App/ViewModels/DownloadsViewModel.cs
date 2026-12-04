using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Haul.Core.Downloads;
using Haul.Core.Util;
using Haul.Services;
using Microsoft.UI.Dispatching;

namespace Haul.ViewModels;

public enum DownloadFilter
{
    All,
    Active,
    Completed,
    Failed,
}

/// <summary>The downloads list, kept in step with the engine on the UI thread.</summary>
public sealed partial class DownloadsViewModel : ObservableObject
{
    private readonly DownloadManager _manager = AppServices.Downloads;
    private readonly Dictionary<Guid, DownloadItemViewModel> _rows = [];
    private readonly Dictionary<string, PackageViewModel> _packages = [];
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private int _syncQueued;

    public DownloadsViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _manager.ListChanged += (_, _) =>
        {
            // Coalesce bursts of changes into one UI update.
            if (Interlocked.Exchange(ref _syncQueued, 1) == 0)
            {
                _dispatcher.TryEnqueue(Sync);
            }
        };

        FinishActions.Changed += (_, _) => _dispatcher.TryEnqueue(UpdateSummary);
        SchedulerService.Changed += (_, _) => _dispatcher.TryEnqueue(UpdateSummary);

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Sync();
    }

    /// <summary>The visible rows: <see cref="PackageViewModel"/> headers and <see cref="DownloadItemViewModel"/> downloads.</summary>
    public ObservableCollection<object> Items { get; } = [];

    public IEnumerable<PackageViewModel> Packages => _packages.Values;

    /// <summary>Folds a package away or opens it.</summary>
    public void Toggle(PackageViewModel package)
    {
        package.IsExpanded = !package.IsExpanded;
        Sync();
    }

    public void SetAllExpanded(bool expanded)
    {
        foreach (var package in _packages.Values)
        {
            package.IsExpanded = expanded;
        }
        Sync();
    }

    [ObservableProperty]
    public partial DownloadFilter Filter { get; set; }

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    [ObservableProperty]
    public partial string TotalSpeedText { get; set; } = "";

    [ObservableProperty]
    public partial int ActiveCount { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    [ObservableProperty]
    public partial bool HasNoMatches { get; set; }

    /// <summary>The schedule is holding the queue.</summary>
    [ObservableProperty]
    public partial bool IsHeld { get; set; }

    [ObservableProperty]
    public partial string HoldText { get; set; } = "";

    partial void OnFilterChanged(DownloadFilter value) => Sync();

    partial void OnSearchChanged(string value) => Sync();

    private void Tick()
    {
        foreach (var row in _rows.Values)
        {
            if (row.Item.IsActive || row.Status == DownloadStatus.Queued || row.Item.Extraction == ExtractState.Extracting
                || row.Item.Verification == VerifyState.Checking)
            {
                row.Refresh();
            }
        }

        foreach (var package in _packages.Values)
        {
            package.Refresh();
        }

        UpdateSummary();
    }

    public void Sync()
    {
        Interlocked.Exchange(ref _syncQueued, 0);
        var all = _manager.Items;

        foreach (var item in all)
        {
            if (!_rows.TryGetValue(item.Id, out var row))
            {
                _rows[item.Id] = row = new DownloadItemViewModel(item);
            }
            row.Refresh();
        }

        var live = all.Select(i => i.Id).ToHashSet();
        foreach (var id in _rows.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _rows.Remove(id);
        }

        var wanted = new List<object>();
        var livePackages = new HashSet<string>();
        foreach (var group in Core.Downloads.Packages.Group(all))
        {
            if (!group.IsPackage)
            {
                var row = _rows[group.Items[0].Id];
                row.IsChild = false;
                if (Matches(row.Item))
                {
                    wanted.Add(row);
                }
                continue;
            }

            livePackages.Add(group.Key);
            if (!_packages.TryGetValue(group.Key, out var package))
            {
                _packages[group.Key] = package = new PackageViewModel(group.Key);
            }

            var rows = group.Items.Select(i => _rows[i.Id]).ToList();
            package.SetRows(rows);
            package.Name = group.Name;
            package.Refresh();

            // A search for the package's name shows all of it.
            var nameMatches = !string.IsNullOrWhiteSpace(Search) && group.Name.Contains(Search, StringComparison.OrdinalIgnoreCase);
            var shown = rows.Where(r => FilterMatches(r.Item) && (nameMatches || SearchMatches(r.Item))).ToList();
            if (shown.Count == 0)
            {
                continue;
            }

            wanted.Add(package);
            foreach (var row in rows)
            {
                row.IsChild = true;
            }
            if (package.IsExpanded)
            {
                wanted.AddRange(shown);
            }
        }

        foreach (var key in _packages.Keys.Where(k => !livePackages.Contains(k)).ToList())
        {
            _packages.Remove(key);
        }

        ApplyOrder(wanted);

        IsEmpty = all.Count == 0;
        HasNoMatches = !IsEmpty && wanted.Count == 0;
        UpdateSummary();
    }

    /// <summary>Updates the visible list in place so selection and scrolling survive.</summary>
    private void ApplyOrder(List<object> wanted)
    {
        var keep = wanted.ToHashSet();
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(Items[i]))
            {
                Items.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Items.Count && ReferenceEquals(Items[i], wanted[i]))
            {
                continue;
            }

            var existing = Items.IndexOf(wanted[i]);
            if (existing >= 0)
            {
                Items.Move(existing, i);
            }
            else
            {
                Items.Insert(i, wanted[i]);
            }
        }
    }

    private bool Matches(DownloadItem item) => FilterMatches(item) && SearchMatches(item);

    private bool FilterMatches(DownloadItem item) => Filter switch
    {
        DownloadFilter.Active => !item.IsFinished && item.Status != DownloadStatus.Failed,
        DownloadFilter.Completed => item.Status == DownloadStatus.Completed,
        DownloadFilter.Failed => item.Status == DownloadStatus.Failed,
        _ => true,
    };

    private bool SearchMatches(DownloadItem item)
    {
        return (string.IsNullOrWhiteSpace(Search)
            || item.FileName.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || item.Package.Contains(Search, StringComparison.OrdinalIgnoreCase)
            || item.Url.Contains(Search, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateSummary()
    {
        var all = _manager.Items;
        var active = all.Count(i => i.IsActive);
        var queued = all.Count(i => i.Status == DownloadStatus.Queued);
        var done = all.Count(i => i.Status == DownloadStatus.Completed);
        var failed = all.Count(i => i.Status == DownloadStatus.Failed);

        ActiveCount = active + queued;
        TotalSpeedText = FileNames.FormatSpeed(_manager.TotalBytesPerSecond);

        var parts = new List<string>();
        if (active > 0)
        {
            parts.Add($"{active} downloading");
        }
        if (queued > 0)
        {
            parts.Add($"{queued} waiting");
        }
        if (done > 0)
        {
            parts.Add($"{done} finished");
        }
        if (failed > 0)
        {
            parts.Add($"{failed} failed");
        }
        var held = _manager.IsHeld;
        var until = SchedulerService.State.HoldUntil;
        if (held != IsHeld)
        {
            // Queued rows say "On hold" or "Waiting".
            foreach (var row in _rows.Values.Where(r => r.Status == DownloadStatus.Queued))
            {
                row.Refresh();
            }
        }
        IsHeld = held;
        HoldText = until is { } at
            ? $"Downloads continue {SchedulerService.When(at)}."
            : "No start time is scheduled.";
        if (held && queued > 0)
        {
            parts.Add(until is { } t ? $"on hold until {SchedulerService.When(t)}" : "on hold");
        }

        var summary = parts.Count == 0 ? "Nothing in the list" : string.Join(" · ", parts);
        Summary = FinishActions.Then(FinishActions.Current) is { } then ? $"{summary} · {then}" : summary;
    }
}
