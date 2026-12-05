using Haul.Core.Downloads;

namespace Haul.Core.Plugins.Mega;

/// <summary>
/// MEGA file and folder links. A folder becomes its files, in their subfolders; each file then downloads through
/// <see cref="MegaSource"/>, which decrypts it with the key in the link.
/// </summary>
public sealed class MegaPlugin(Uri? api = null) : ILinkPlugin
{
    public string Id => "mega";

    public string Name => "MEGA";

    public string Description =>
        "MEGA file and folder links. Haul decrypts the files as they download, with the key in the link, and checks each against MEGA's own checksum. MEGA's free transfer quota still applies.";

    public IReadOnlyList<string> Examples =>
    [
        "https://mega.nz/file/HANDLE#KEY",
        "https://mega.nz/folder/HANDLE#KEY",
    ];

    public bool CanHandle(Uri uri) => MegaLink.Parse(uri) is not null;

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var link = MegaLink.Parse(uri) ?? throw new PluginException("Not a MEGA link Haul understands.");
        var client = new MegaClient(context.Http, api);
        try
        {
            if (link.Kind == MegaLinkKind.File)
            {
                var file = await client.GetFileAsync(link, withUrl: false, cancellationToken).ConfigureAwait(false);
                return [new ResolvedLink(link.ToUri()) { FileName = file.Name, Size = file.Size }];
            }

            var folder = await client.GetFolderAsync(link, cancellationToken).ConfigureAwait(false);
            if (link.Node is { } picked && !link.NodeIsFolder)
            {
                if (!folder.Nodes.TryGetValue(picked, out var node) || node.IsFolder)
                {
                    throw new PluginException("This file is no longer in the shared MEGA folder.");
                }
                var parent = folder.Nodes.GetValueOrDefault(node.Parent);
                return [new ResolvedLink(link.ToUri()) { FileName = node.Name, Size = node.Size, Package = parent?.Name }];
            }

            var top = link.Node ?? folder.RootHandle;
            if (!folder.Nodes.TryGetValue(top, out var topFolder) || !topFolder.IsFolder)
            {
                throw new PluginException("This folder is no longer in the shared MEGA folder.");
            }

            return [.. folder.FilesUnder(top).Select(file => new ResolvedLink(link.FileInFolder(file.Handle).ToUri())
            {
                FileName = file.Name,
                Size = file.Size,
                Package = topFolder.Name,
                Folder = folder.FoldersBetween(top, file) is { Count: > 0 } path ? string.Join('/', path) : null,
            })];
        }
        catch (SourceException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }
}

/// <summary>Downloads MEGA files: a fresh address from MEGA's API for each run, decrypted as it arrives, checked at the end.</summary>
public sealed class MegaSource(Uri? api = null) : IDownloadSource
{
    public bool CanHandle(Uri link) => MegaLink.Parse(link)?.IsSingleFile == true;

    public async Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var file = await new MegaClient(http, api).GetFileAsync(Parse(link), withUrl: false, cancellationToken).ConfigureAwait(false);
        return new SourceInfo(file.Name, file.Size);
    }

    public async Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        var file = await new MegaClient(http, api).GetFileAsync(Parse(link), withUrl: true, cancellationToken).ConfigureAwait(false);
        return new SourceTarget(file.DownloadUrl!, file.Name, file.Size)
        {
            Decoder = new MegaCtrDecoder(file.Key),
            Verify = (path, progress, token) => VerifyAsync(path, file.Key, progress, token),
        };
    }

    private static async Task<string> VerifyAsync(string path, MegaFileKey key, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        var mac = await MegaCrypto.ComputeMacAsync(stream, stream.Length, key, progress, cancellationToken).ConfigureAwait(false);
        return mac.AsSpan().SequenceEqual(key.MetaMac)
            ? "Matches MEGA's checksum"
            : throw new InvalidDataException("The file doesn't match MEGA's checksum. It may be damaged.");
    }

    private static MegaLink Parse(Uri link) =>
        MegaLink.Parse(link) ?? throw new SourceException("Not a MEGA link Haul understands.", permanent: true);
}
