using System.Text.Json;
using System.Text.Json.Serialization;
using Haul.Core.Settings;

namespace Haul.Core.Downloads;

/// <summary>Keeps the download list, including resume points, in a JSON file.</summary>
public sealed class DownloadStore(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _writeGate = new();

    public List<DownloadItem> Load()
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<List<DownloadItem>>(File.ReadAllText(path), Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Keep the broken file for inspection and start with an empty list.
            try
            {
                File.Copy(path, path + ".broken", overwrite: true);
            }
            catch (IOException)
            {
            }
        }

        return [];
    }

    public void Save(IEnumerable<DownloadItem> items)
    {
        // Copy each item under its lock so segments are not changed mid-write.
        var snapshot = items.Select(Snapshot).ToList();
        var json = JsonSerializer.Serialize(snapshot, Json);
        lock (_writeGate)
        {
            AtomicFile.WriteAllText(path, json);
        }
    }

    private static DownloadItem Snapshot(DownloadItem item) => new()
    {
        Id = item.Id,
        Url = item.Url,
        ResolvedUrl = item.ResolvedUrl,
        FileName = item.FileName,
        Directory = item.Directory,
        Package = item.Package,
        TotalBytes = item.TotalBytes,
        SupportsRanges = item.SupportsRanges,
        Version = item.Version,
        Status = item.Status,
        Error = item.Error,
        Attempts = item.Attempts,
        Mirrors = [.. item.Mirrors],
        MaxConnections = item.MaxConnections,
        SpeedLimitKBps = item.SpeedLimitKBps,
        Extract = item.Extract,
        AddedAt = item.AddedAt,
        CompletedAt = item.CompletedAt,
        ExpectedHash = item.ExpectedHash,
        Handler = item.Handler,
        Password = item.Password,
        Cookies = item.Cookies,
        Referrer = item.Referrer,
        Extraction = item.Extraction,
        ExtractMessage = item.ExtractMessage,
        ExtractedTo = item.ExtractedTo,
        Conversion = item.Conversion,
        ConvertMessage = item.ConvertMessage,
        ConvertedTo = item.ConvertedTo,
        Verification = item.Verification,
        VerifyMessage = item.VerifyMessage,
        Segments = [.. item.SnapshotSegments().Select(s => new DownloadSegment { Start = s.Start, End = s.End, Downloaded = s.Downloaded })],
    };
}
