using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Plugins;
using Haul.Core.Util;
using Haul.Services;
using Microsoft.UI.Dispatching;

namespace Haul.ViewModels;

public enum LinkState
{
    Checking,
    Online,
    Offline,
}

public sealed partial class LinkRowViewModel : ObservableObject
{
    public LinkRowViewModel(Uri uri, ResolvedLink? hint = null, string? via = null)
    {
        Uri = uri;
        Hint = hint;
        Via = via;
        FileName = FileNames.Sanitize(hint?.FileName ?? FileNames.FromUrl(uri), uri.Host);
        Package = hint?.Package ?? LinkExtractor.SuggestPackage(FileName);
        Glyph = DownloadItemViewModel.GlyphFor(FileName);
        SizeText = hint?.Size >= 0 ? FileNames.FormatBytes(hint.Size) : "";
    }

    /// <summary>What a plugin already knew about this file.</summary>
    public ResolvedLink? Hint { get; }

    /// <summary>The plugin that found this file, if any.</summary>
    public string? Via { get; }

    public string? ExpectedHash => Hint?.ExpectedHash;

    public long KnownSize => Probe?.Size >= 0 ? Probe.Size : Hint?.Size ?? -1;

    public Uri Uri { get; }

    public string Url => Uri.AbsoluteUri;

    public string Host => Uri.Host;

    public ProbeResult? Probe { get; private set; }

    [ObservableProperty]
    public partial string FileName { get; set; }

    [ObservableProperty]
    public partial string Package { get; set; }

    [ObservableProperty]
    public partial string Glyph { get; set; }

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = true;

    [ObservableProperty]
    public partial LinkState State { get; set; }

    [ObservableProperty]
    public partial string SizeText { get; set; } = "";

    [ObservableProperty]
    public partial string StateText { get; set; } = "Checking…";

    [ObservableProperty]
    public partial bool IsChecking { get; set; } = true;

    [ObservableProperty]
    public partial bool IsOnline { get; set; }

    [ObservableProperty]
    public partial bool IsOffline { get; set; }

    /// <summary>The package a link list put it in; kept when the file name turns out different.</summary>
    public string? FixedPackage { get; private set; }

    /// <summary>The folder a link list asked for; the grabber's destination when null.</summary>
    public string? SaveDirectory { get; set; }

    /// <summary>Starts downloading as soon as it's checked, without waiting in the grabber.</summary>
    public bool AutoStart { get; set; }

    /// <summary>Takes on what a link list said about its links.</summary>
    public void Apply(LinkJob job, string? password)
    {
        if (job.Package is { } package)
        {
            FixedPackage = Package = package;
        }
        SaveDirectory = job.Directory;
        Password = password;
    }

    /// <summary>The archive password to extract it with.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPassword))]
    public partial string? Password { get; set; }

    public bool HasPassword => !string.IsNullOrEmpty(Password);

    /// <summary>It's a ZIP whose contents can be listed before downloading it.</summary>
    [ObservableProperty]
    public partial bool CanLookInside { get; set; }

    /// <summary>" · 2 mirrors" or " · Mirror of the example.com link", or nothing.</summary>
    [ObservableProperty]
    public partial string MirrorNote { get; set; } = "";

    /// <summary>What Haul already has of this link, if anything.</summary>
    public Duplicate? Duplicate { get; private set; }

    [ObservableProperty]
    public partial bool IsDuplicate { get; set; }

    /// <summary>" · Already in your list" after the state, or nothing.</summary>
    [ObservableProperty]
    public partial string DuplicateNote { get; set; } = "";

    /// <summary>Flags the row. It is unticked when it first turns out to be a duplicate; ticking it again sticks.</summary>
    public void SetDuplicate(Duplicate? duplicate)
    {
        var was = IsDuplicate;
        Duplicate = duplicate;
        IsDuplicate = duplicate is not null;
        DuplicateNote = duplicate is null ? "" : " · " + duplicate.Describe();
        if (IsDuplicate && !was)
        {
            IsChecked = false;
        }
    }

    public DownloadRequest ToRequest(string? directory, bool start = true) => new(Url)
    {
        FileName = FileName,
        Package = Package,
        Directory = SaveDirectory ?? directory,
        Size = KnownSize,
        SupportsRanges = Probe?.SupportsRanges ?? false,
        ResolvedUrl = Probe?.FinalUri?.AbsoluteUri,
        ExpectedHash = ExpectedHash,
        Subfolder = Hint?.Folder,
        Handler = Hint?.Handler,
        Referrer = Hint?.Referrer,
        Password = Password,
        Start = start,
    };

    public void SetOnline(ProbeResult probe)
    {
        Probe = probe;
        // A plugin's name is better than whatever the CDN's link looks like.
        FileName = FileNames.Sanitize(Hint?.FileName ?? probe.FileName);
        Package = FixedPackage ?? Hint?.Package ?? LinkExtractor.SuggestPackage(FileName);
        Glyph = DownloadItemViewModel.GlyphFor(FileName);
        SizeText = KnownSize >= 0 ? FileNames.FormatBytes(KnownSize) : "Unknown size";
        State = LinkState.Online;
        StateText = (probe.SupportsRanges ? "Online · resumable" : "Online")
            + (Via is null ? "" : $" · via {Via}")
            + (ExpectedHash is null ? "" : " · checksum");
        IsChecking = false;
        IsOnline = true;
        CanLookInside = probe.SupportsRanges && Core.Archives.RemoteZip.CanPreview(FileName);
    }

    public void SetOffline(string reason)
    {
        State = LinkState.Offline;
        StateText = reason;
        IsChecking = false;
        IsOffline = true;
        IsChecked = false;
    }
}

/// <summary>
/// Collects links from pasted text or the clipboard, checks each one (name, size, resumable),
/// and hands the chosen ones to the download queue.
/// </summary>
public sealed partial class LinkGrabberViewModel : ObservableObject
{
    private readonly DispatcherQueue _dispatcher;
    private readonly SemaphoreSlim _probeSlots = new(6);

    public LinkGrabberViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Rows.CollectionChanged += (_, _) => UpdateCounts();
    }

    public ObservableCollection<LinkRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    public partial string Destination { get; set; } = AppServices.Settings.Current.DownloadDirectory;

    [ObservableProperty]
    public partial int CheckedCount { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    /// <summary>The password found in the text last given to <see cref="AddText"/>, if any.</summary>
    public string? FoundPassword { get; private set; }

    /// <summary>
    /// Adds the links found in <paramref name="text"/>. Returns how many were new. A password given in the
    /// text ("Password: abc") goes with them.
    /// </summary>
    public int AddText(string text) => AddJob(new LinkJob(text));

    /// <summary>Adds the links a numbered range stands for, as one package. Returns how many were new.</summary>
    public int AddRange(LinkRange range) => AddJob(new LinkJob(string.Join('\n', range.Links), range.Package));

    /// <summary>
    /// Adds the links of a job (from text, or a link list file), with its package, folder and password.
    /// With <paramref name="autoStart"/> they start once checked instead of waiting in the grabber.
    /// </summary>
    public int AddJob(LinkJob job, bool autoStart = false)
    {
        var existing = Rows.Select(r => r.Url).ToHashSet();
        var added = 0;
        FoundPassword = job.Password ?? LinkExtractor.ExtractPasswords(job.Text).FirstOrDefault();
        foreach (var uri in LinkExtractor.Extract(job.Text))
        {
            if (!existing.Add(uri.AbsoluteUri))
            {
                continue;
            }

            var row = NewRow(uri);
            row.Apply(job, FoundPassword);
            row.AutoStart = job.AutoStart ?? autoStart;
            Rows.Add(row);
            CheckDuplicate(row);
            added++;
            _ = ResolveAsync(row);
        }

        // Links already worked out (a Metalink file): each mirror is a row, grouped by name and size.
        foreach (var link in job.Links ?? [])
        {
            if (!existing.Add(link.Url.AbsoluteUri))
            {
                continue;
            }

            var row = NewRow(link.Url, link, job.Via);
            row.Apply(job, FoundPassword);
            row.AutoStart = job.AutoStart ?? autoStart;
            Rows.Add(row);
            CheckDuplicate(row);
            added++;
            _ = ProbeAsync(row);
        }

        return added;
    }

    private LinkRowViewModel NewRow(Uri uri, ResolvedLink? hint = null, string? via = null)
    {
        var row = new LinkRowViewModel(uri, hint, via);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LinkRowViewModel.IsChecked) or nameof(LinkRowViewModel.State))
            {
                UpdateCounts();
            }
        };
        return row;
    }

    /// <summary>Lets plugins expand the link (a release page into its files…), then checks each file.</summary>
    private async Task ResolveAsync(LinkRowViewModel row)
    {
        Resolution resolution;
        await _probeSlots.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            resolution = await AppServices.Plugins.ResolveAsync(row.Uri, timeout.Token);
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                PluginException p => p.Message,
                OperationCanceledException => "No response",
                _ => "Unreachable",
            };
            _dispatcher.TryEnqueue(() => row.SetOffline(reason));
            return;
        }
        finally
        {
            _probeSlots.Release();
        }

        if (resolution.Kind == ResolutionKind.Direct)
        {
            await ProbeAsync(row);
            return;
        }

        // Replace the pasted link with the files the plugin found.
        _dispatcher.TryEnqueue(() =>
        {
            var index = Rows.IndexOf(row);
            if (index < 0)
            {
                return; // removed meanwhile
            }

            Rows.RemoveAt(index);
            var existing = Rows.Select(r => r.Url).ToHashSet();
            foreach (var link in resolution.Links)
            {
                if (!existing.Add(link.Url.AbsoluteUri))
                {
                    continue;
                }

                var child = NewRow(link.Url, link, resolution.PluginName);
                child.Apply(new LinkJob("", row.FixedPackage, null, row.SaveDirectory), row.Password);
                child.AutoStart = row.AutoStart;
                Rows.Insert(Math.Min(index++, Rows.Count), child);
                CheckDuplicate(child);
                _ = ProbeAsync(child);
            }
        });
    }

    private async Task ProbeAsync(LinkRowViewModel row)
    {
        // A helper program (yt-dlp) downloads it, and already said what it is: a web request would only find the page.
        if (row.Hint is { Handler: not null } hint)
        {
            if (hint.Handler == Core.Video.YtDlp.Handler && AppServices.Videos.YtDlp is null)
            {
                _dispatcher.TryEnqueue(() => row.SetOffline("Needs yt-dlp. Get it in Settings > Video sites."));
                return;
            }
            _dispatcher.TryEnqueue(() =>
            {
                row.SetOnline(new ProbeResult(row.Uri, hint.FileName ?? "video", hint.Size, false, null));
                CheckDuplicate(row);
                if (row.AutoStart && row.IsChecked && Rows.Contains(row))
                {
                    StartRows([row], startNow: true);
                }
            });
            return;
        }

        await _probeSlots.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var probe = await LinkProbe.ProbeAsync(AppServices.Http, row.Uri, timeout.Token);
            _dispatcher.TryEnqueue(() =>
            {
                row.SetOnline(probe);
                CheckDuplicate(row);
                if (row.AutoStart && row.IsChecked && Rows.Contains(row))
                {
                    StartRows([row], startNow: true);
                }
            });
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                HttpRequestException { StatusCode: { } code } => $"Offline ({(int)code})",
                SourceException source => source.Message,
                OperationCanceledException => "No response",
                _ => "Unreachable",
            };
            _dispatcher.TryEnqueue(() => row.SetOffline(reason));
        }
        finally
        {
            _probeSlots.Release();
        }
    }

    public int StartChecked(bool startNow)
    {
        RecheckDuplicates(); // a browser may have handed one of them over since; ones ticked again on purpose stay ticked
        return StartRows(Rows.Where(r => r.IsChecked && r.State != LinkState.Offline).ToList(), startNow);
    }

    private int StartRows(List<LinkRowViewModel> chosen, bool startNow)
    {
        if (chosen.Count == 0)
        {
            return 0;
        }

        // One download per file: the first link of a file, with the others as its mirrors. The redirect target
        // only helps spot duplicates; the download resolves the link afresh when it starts.
        var files = ByFile(chosen);
        AppServices.Downloads.Add(files.Select(links => links[0].ToRequest(TargetDirectory, startNow) with
        {
            ResolvedUrl = null,
            Mirrors = [.. links.Skip(1).Select(r => r.Url)],
            Password = links.Select(r => r.Password).FirstOrDefault(p => !string.IsNullOrEmpty(p)),
        }));

        foreach (var row in chosen)
        {
            Rows.Remove(row);
        }

        return files.Count;
    }

    public void Remove(IEnumerable<LinkRowViewModel> rows)
    {
        foreach (var row in rows.ToList())
        {
            Rows.Remove(row);
        }
    }

    public void RemoveOffline() => Remove(Rows.Where(r => r.State == LinkState.Offline));

    public void RemoveDuplicates() => Remove(Rows.Where(r => r.IsDuplicate));

    /// <summary>
    /// The rows a package password applies to: every link in the packages of <paramref name="selected"/>,
    /// or every link when nothing is selected.
    /// </summary>
    public List<LinkRowViewModel> PackageRows(IEnumerable<LinkRowViewModel> selected)
    {
        var packages = selected.Select(r => r.Package).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return packages.Count == 0 ? [.. Rows] : [.. Rows.Where(r => packages.Contains(r.Package))];
    }

    public static void SetPassword(IEnumerable<LinkRowViewModel> rows, string? password)
    {
        foreach (var row in rows)
        {
            row.Password = string.IsNullOrEmpty(password) ? null : password;
        }
    }

    /// <summary>The folder to pass on: null means the settings' download folder (and its package subfolders).</summary>
    private string? TargetDirectory =>
        string.Equals(Destination, AppServices.Settings.Current.DownloadDirectory, StringComparison.OrdinalIgnoreCase) ? null : Destination;

    private void CheckDuplicate(LinkRowViewModel row)
    {
        row.SetDuplicate(AppServices.Downloads.FindDuplicate(row.ToRequest(TargetDirectory)));
        UpdateCounts();
    }

    /// <summary>Checks every row again, e.g. after the destination changed or downloads were removed.</summary>
    public void RecheckDuplicates()
    {
        foreach (var row in Rows.ToList())
        {
            CheckDuplicate(row);
        }
    }

    partial void OnDestinationChanged(string value) => RecheckDuplicates();

    public void Clear() => Rows.Clear();

    public void SetAllChecked(bool value)
    {
        foreach (var row in Rows)
        {
            row.IsChecked = value && row.State != LinkState.Offline;
        }
    }

    /// <summary>
    /// What makes two links the same file: the same name and size (once checked). Links whose size is unknown
    /// are never taken for mirrors.
    /// </summary>
    private static string? MirrorKey(LinkRowViewModel row) =>
        row.State == LinkState.Online && row.KnownSize > 0 ? row.FileName.ToLowerInvariant() + "|" + row.KnownSize : null;

    /// <summary>The rows grouped by the file they point at, in list order.</summary>
    private static List<List<LinkRowViewModel>> ByFile(IEnumerable<LinkRowViewModel> rows)
    {
        var files = new List<List<LinkRowViewModel>>();
        var byKey = new Dictionary<string, List<LinkRowViewModel>>();
        foreach (var row in rows)
        {
            if (MirrorKey(row) is { } key && byKey.TryGetValue(key, out var file))
            {
                file.Add(row);
                continue;
            }

            file = [row];
            files.Add(file);
            if (MirrorKey(row) is { } newKey)
            {
                byKey[newKey] = file;
            }
        }
        return files;
    }

    private void UpdateMirrorNotes()
    {
        foreach (var file in ByFile(Rows))
        {
            var first = file[0];
            var others = file.Count - 1;
            first.MirrorNote = others == 0 ? "" : $" · {others} mirror{(others == 1 ? "" : "s")}";
            foreach (var mirror in file.Skip(1))
            {
                mirror.MirrorNote = $" · Mirror of the {first.Host} link";
            }
        }
    }

    private void UpdateCounts()
    {
        UpdateMirrorNotes();
        var files = ByFile(Rows.Where(r => r.IsChecked && r.State != LinkState.Offline));
        CheckedCount = files.Count;
        IsEmpty = Rows.Count == 0;

        var checking = Rows.Count(r => r.State == LinkState.Checking);
        var offline = Rows.Count(r => r.State == LinkState.Offline);
        var duplicates = Rows.Count(r => r.IsDuplicate);
        // A file with mirrors downloads once, so it counts once.
        var size = files.Select(f => f[0]).Where(r => r.Probe?.Size > 0).Sum(r => r.Probe!.Size);
        var parts = new List<string> { $"{Rows.Count} link{(Rows.Count == 1 ? "" : "s")}" };
        if (checking > 0)
        {
            parts.Add($"{checking} checking");
        }
        if (offline > 0)
        {
            parts.Add($"{offline} offline");
        }
        if (duplicates > 0)
        {
            parts.Add($"{duplicates} already added");
        }
        var mirrors = Rows.Count(r => r.MirrorNote.StartsWith(" · Mirror of", StringComparison.Ordinal));
        if (mirrors > 0)
        {
            parts.Add($"{mirrors} mirror{(mirrors == 1 ? "" : "s")}");
        }
        if (size > 0)
        {
            parts.Add($"{FileNames.FormatBytes(size)} selected");
        }
        Summary = string.Join(" · ", parts);
    }
}
