namespace Haul.Core.Settings;

/// <summary>A browser extension allowed to send links to Haul.</summary>
public sealed class PairedBrowser
{
    /// <summary>The extension's origin, e.g. <c>chrome-extension://abc…</c>; its token works only from there.</summary>
    public string Origin { get; set; } = "";

    /// <summary>What the extension called its browser, e.g. "Microsoft Edge".</summary>
    public string Name { get; set; } = "";

    /// <summary>SHA-256 of the token, in hex; the token itself is only ever held by the extension.</summary>
    public string TokenHash { get; set; } = "";

    public DateTimeOffset PairedAt { get; set; }

    public PairedBrowser Clone() => (PairedBrowser)MemberwiseClone();
}
