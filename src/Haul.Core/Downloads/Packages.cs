namespace Haul.Core.Downloads;

/// <summary>Downloads that belong together, such as the parts of one release.</summary>
/// <param name="Key">Identifies the package; the package name, ignoring case.</param>
public sealed record PackageGroup(string Key, string Name, IReadOnlyList<DownloadItem> Items)
{
    /// <summary>Whether this is a real package; a lone download is shown on its own.</summary>
    public bool IsPackage => Items.Count > 1;
}

public static class Packages
{
    public static string KeyOf(DownloadItem item) =>
        string.IsNullOrWhiteSpace(item.Package) ? "#" + item.Id.ToString("N") : item.Package.Trim().ToLowerInvariant();

    /// <summary>
    /// Groups downloads by package, keeping the list's order: a package sits where its first download is,
    /// and its downloads keep their order within it.
    /// </summary>
    public static IReadOnlyList<PackageGroup> Group(IEnumerable<DownloadItem> items)
    {
        var order = new List<string>();
        var groups = new Dictionary<string, List<DownloadItem>>();
        foreach (var item in items)
        {
            var key = KeyOf(item);
            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
                order.Add(key);
            }
            list.Add(item);
        }

        return [.. order.Select(key =>
        {
            var list = groups[key];
            var name = string.IsNullOrWhiteSpace(list[0].Package) ? list[0].FileName : list[0].Package.Trim();
            return new PackageGroup(key, name, list);
        })];
    }
}
