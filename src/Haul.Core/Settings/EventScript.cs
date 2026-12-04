namespace Haul.Core.Settings;

public enum ScriptEvent
{
    /// <summary>A download finished (before it is checked or extracted).</summary>
    DownloadFinished,

    /// <summary>A download failed for good: no retries or mirrors left.</summary>
    DownloadFailed,

    /// <summary>An archive (or multi-part set) was extracted.</summary>
    ExtractionFinished,

    /// <summary>Every download of a package finished, and was checked and extracted.</summary>
    PackageFinished,

    /// <summary>Nothing is left to download, check or extract.</summary>
    AllFinished,
}

/// <summary>"When this happens, run this program."</summary>
public sealed class EventScript
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public bool Enabled { get; set; } = true;

    public ScriptEvent Event { get; set; }

    /// <summary>The program or script to run: an .exe, .bat, .cmd or .ps1 (anything else opens with its app).</summary>
    public string Program { get; set; } = "";

    /// <summary>Arguments, with placeholders such as <c>{file}</c> filled in for each run.</summary>
    public string Arguments { get; set; } = "";

    /// <summary>Show the console window instead of running hidden.</summary>
    public bool ShowWindow { get; set; }

    public EventScript Clone() => (EventScript)MemberwiseClone();
}
