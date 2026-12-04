using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Haul.Core.Downloads;
using Haul.Core.Settings;
using Haul.Core.Util;

namespace Haul.Core.Scripts;

/// <summary>
/// Runs the user's event scripts: when a download finishes or fails, an archive is extracted, a package is done,
/// or everything is done. Details reach the program as placeholders in its arguments (<c>{file}</c>) and as
/// <c>HAUL_*</c> environment variables. Every run is written to a log.
/// </summary>
public sealed partial class ScriptRunner : IDisposable
{
    /// <summary>The placeholders, with what each one is, for the settings page.</summary>
    public static readonly IReadOnlyList<(string Name, string Meaning)> Placeholders =
    [
        ("file", "the downloaded file's full path"),
        ("name", "its file name"),
        ("folder", "the folder it's in"),
        ("url", "the link"),
        ("package", "the package name"),
        ("size", "the size in bytes"),
        ("extracted", "where it was extracted to"),
        ("error", "why it failed"),
        ("count", "how many downloads (package finished)"),
        ("event", "what happened"),
    ];

    private const long MaxLogBytes = 512 * 1024;

    private readonly DownloadManager _manager;
    private readonly Func<HaulSettings> _settings;
    private readonly string? _logPath;
    private readonly Func<ProcessStartInfo, Task<int?>> _run;

    /// <summary>
    /// Scripts run one at a time, in the order things happened, each after the one before has ended (or has run
    /// for two minutes): an extraction script is done before the package script starts.
    /// </summary>
    private readonly Channel<(EventScript Script, IReadOnlyDictionary<string, string> Values)> _queue =
        Channel.CreateUnbounded<(EventScript, IReadOnlyDictionary<string, string>)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _gate = new();

    /// <summary>Packages seen with something still to do; each runs its scripts once it's all done.</summary>
    private readonly HashSet<string> _open = [];

    /// <param name="logPath">Where to log each run; null logs nothing.</param>
    /// <param name="run">Starts a process and returns its exit code (null if it did not end in time); for tests.</param>
    public ScriptRunner(DownloadManager manager, Func<HaulSettings> settings, string? logPath,
        Func<ProcessStartInfo, Task<int?>>? run = null)
    {
        _manager = manager;
        _settings = settings;
        _logPath = logPath;
        _run = run ?? RunProcessAsync;

        manager.Completed += OnCompleted;
        manager.Failed += OnFailed;
        manager.Extracted += OnExtracted;
        manager.ListChanged += OnListChanged;
        manager.BusyChanged += OnBusyChanged;
        OnListChanged(null, EventArgs.Empty); // what's unfinished at the start
        _ = Task.Run(WorkAsync);
    }

    private async Task WorkAsync()
    {
        await foreach (var (script, values) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            await RunAsync(script, values).ConfigureAwait(false);
        }
    }

    /// <summary>Raised (on any thread) when a script could not be started; the argument says why.</summary>
    public event EventHandler<string>? ScriptFailed;

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _manager.Completed -= OnCompleted;
        _manager.Failed -= OnFailed;
        _manager.Extracted -= OnExtracted;
        _manager.ListChanged -= OnListChanged;
        _manager.BusyChanged -= OnBusyChanged;
    }

    public static string Describe(ScriptEvent e) => e switch
    {
        ScriptEvent.DownloadFinished => "Download finished",
        ScriptEvent.DownloadFailed => "Download failed",
        ScriptEvent.ExtractionFinished => "Archive extracted",
        ScriptEvent.PackageFinished => "Package finished",
        _ => "All downloads finished",
    };

    private void OnCompleted(object? sender, DownloadItem item) => Raise(ScriptEvent.DownloadFinished, ItemValues(item));

    private void OnFailed(object? sender, DownloadItem item) => Raise(ScriptEvent.DownloadFailed, ItemValues(item));

    private void OnExtracted(object? sender, DownloadItem item) => Raise(ScriptEvent.ExtractionFinished, ItemValues(item));

    private void OnBusyChanged(object? sender, bool busy)
    {
        // Not when the user paused what was left: that isn't finishing.
        if (!busy && !_manager.Items.Any(i => i.Status is DownloadStatus.Paused or DownloadStatus.Queued))
        {
            Raise(ScriptEvent.AllFinished, new Dictionary<string, string>
            {
                ["folder"] = _settings().DownloadDirectory,
                ["count"] = _manager.Items.Count(i => i.Status == DownloadStatus.Completed).ToString(CultureInfo.InvariantCulture),
            });
        }
    }

    private void OnListChanged(object? sender, EventArgs e)
    {
        var finished = new List<List<DownloadItem>>();
        var packages = _manager.Items.Where(i => i.Package.Length > 0)
            .GroupBy(i => i.Package + "|" + i.Directory.ToLowerInvariant());
        lock (_gate)
        {
            var present = new HashSet<string>();
            foreach (var package in packages)
            {
                present.Add(package.Key);
                if (!package.All(_manager.IsSettled))
                {
                    _open.Add(package.Key);
                }
                else if (_open.Remove(package.Key))
                {
                    finished.Add([.. package]);
                }
            }
            _open.IntersectWith(present); // removed from the list
        }

        foreach (var package in finished)
        {
            var first = package[0];
            Raise(ScriptEvent.PackageFinished, new Dictionary<string, string>
            {
                ["file"] = first.FullPath,
                ["name"] = first.FileName,
                ["folder"] = first.Directory,
                ["url"] = first.Url,
                ["package"] = first.Package,
                ["size"] = package.Sum(i => Math.Max(i.TotalBytes, i.ReceivedBytes)).ToString(CultureInfo.InvariantCulture),
                ["extracted"] = package.Select(i => i.ExtractedTo).FirstOrDefault(p => p is not null) ?? "",
                ["count"] = package.Count.ToString(CultureInfo.InvariantCulture),
            });
        }
    }

    private static Dictionary<string, string> ItemValues(DownloadItem item) => new()
    {
        ["file"] = item.FullPath,
        ["name"] = item.FileName,
        ["folder"] = item.Directory,
        ["url"] = item.Url,
        ["package"] = item.Package,
        ["size"] = Math.Max(item.TotalBytes, item.ReceivedBytes).ToString(CultureInfo.InvariantCulture),
        ["extracted"] = item.ExtractedTo ?? "",
        ["error"] = item.Error ?? "",
        ["count"] = "1",
    };

    private void Raise(ScriptEvent e, Dictionary<string, string> values)
    {
        var scripts = _settings().Scripts.Where(s => s.Enabled && s.Event == e && s.Program.Trim().Length > 0).ToList();
        if (scripts.Count == 0)
        {
            return;
        }

        values["event"] = e.ToString();
        foreach (var script in scripts)
        {
            _queue.Writer.TryWrite((script, values));
        }
    }

    /// <summary>Runs one script now with the given values, e.g. to try it out from the settings page.</summary>
    public async Task<string> RunAsync(EventScript script, IReadOnlyDictionary<string, string> values)
    {
        string result;
        try
        {
            var exit = await _run(Build(script, values)).ConfigureAwait(false);
            result = exit is null ? "still running" : $"exit code {exit}";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            result = "couldn't start: " + ex.Message;
            ScriptFailed?.Invoke(this, $"{Path.GetFileName(script.Program)}: {ex.Message}");
        }

        Log($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Describe(script.Event)}  {script.Program} {script.Arguments}  ({Fill(values, "file")})  -> {result}");
        return result;
    }

    private static string Fill(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var v) && v.Length > 0 ? v : "-";

    /// <summary>
    /// The process to start: the arguments are split first and the placeholders filled in afterwards, so a file
    /// name can never add or change arguments. Batch files run through cmd.exe with every argument quoted.
    /// </summary>
    public static ProcessStartInfo Build(EventScript script, IReadOnlyDictionary<string, string> values)
    {
        var program = Environment.ExpandEnvironmentVariables(script.Program.Trim().Trim('"'));
        var arguments = CommandLine.Split(script.Arguments).Select(a => Expand(a, values)).ToList();
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = !script.ShowWindow };

        switch (Path.GetExtension(program).ToLowerInvariant())
        {
            case ".exe" or ".com":
                info.FileName = program;
                arguments.ForEach(info.ArgumentList.Add);
                break;
            case ".ps1":
                info.FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                foreach (var a in (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", program])
                {
                    info.ArgumentList.Add(a);
                }
                arguments.ForEach(info.ArgumentList.Add);
                break;
            case ".bat" or ".cmd":
                // cmd.exe has its own rules: quote everything, and drop quotes from values so none can close one.
                info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                var line = new StringBuilder("/d /s /c \"");
                line.Append('"').Append(program.Replace("\"", "")).Append('"');
                foreach (var a in arguments)
                {
                    line.Append(" \"").Append(a.Replace("\"", "")).Append('"');
                }
                info.Arguments = line.Append('"').ToString();
                break;
            default:
                // Anything else (.py, .vbs, …) opens with the program Windows has for it.
                info.UseShellExecute = true;
                info.FileName = program;
                info.Arguments = string.Join(' ', arguments.Select(Quote));
                info.WindowStyle = script.ShowWindow ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden;
                return info; // a shell start can't take environment variables
        }

        foreach (var (name, _) in Placeholders)
        {
            info.Environment["HAUL_" + name.ToUpperInvariant()] = values.TryGetValue(name, out var v) ? v : "";
        }
        if (values.TryGetValue("folder", out var folder) && Directory.Exists(folder))
        {
            info.WorkingDirectory = folder;
        }
        return info;
    }

    /// <summary>Fills in <c>{file}</c>-style placeholders; unknown ones are left as they are.</summary>
    public static string Expand(string text, IReadOnlyDictionary<string, string> values) =>
        PlaceholderPattern().Replace(text, m =>
        {
            var key = m.Groups[1].Value.ToLowerInvariant();
            return values.TryGetValue(key, out var v) ? v
                : Placeholders.Any(p => p.Name == key) ? "" : m.Value;
        });

    private static string Quote(string a) =>
        a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c == '"') ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderPattern();

    private static async Task<int?> RunProcessAsync(ProcessStartInfo info)
    {
        using var process = Process.Start(info);
        if (process is null)
        {
            return null; // handed to another program that was already open
        }

        // Wait a while for the exit code, for the log; a program that keeps running is left to run.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private void Log(string line)
    {
        if (_logPath is null)
        {
            return;
        }

        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_logPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    // Keep the newer half.
                    var text = File.ReadAllText(_logPath);
                    var cut = text.IndexOf('\n', text.Length / 2);
                    File.WriteAllText(_logPath, cut < 0 ? "" : text[(cut + 1)..]);
                }
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }
}
