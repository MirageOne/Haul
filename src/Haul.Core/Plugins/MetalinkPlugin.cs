using Haul.Core.Links;

namespace Haul.Core.Plugins;

/// <summary>A link to a .meta4 or .metalink file becomes the files it describes, each with its mirrors and checksum.</summary>
public sealed class MetalinkPlugin : ILinkPlugin
{
    public string Id => "metalink";

    public string Name => "Metalink";

    public string Description => "Metalink files (.meta4, .metalink): each file they list, with every mirror that has it and its checksum, checked after the download.";

    public IReadOnlyList<string> Examples => ["https://download.example.org/releases/app-2.0.iso.meta4"];

    public bool CanHandle(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && Metalink.IsMetalinkName(uri.AbsolutePath);

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/metalink4+xml, application/metalink+xml;q=0.9, */*;q=0.5");
        using var response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new PluginException(response.StatusCode == System.Net.HttpStatusCode.NotFound
                ? "This Metalink file isn't there (404)."
                : $"The site answered {(int)response.StatusCode} ({response.StatusCode}).");
        }
        if (response.Content.Headers.ContentLength > Metalink.MaxSize)
        {
            throw new PluginException("This file is too big to be a Metalink file.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[Metalink.MaxSize + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
        }
        if (total > Metalink.MaxSize)
        {
            throw new PluginException("This file is too big to be a Metalink file.");
        }

        var name = Uri.UnescapeDataString(uri.AbsolutePath.Split('/')[^1]);
        try
        {
            var links = Metalink.Parse(buffer, total, Metalink.PackageFor(name));
            return links.Count > 0 ? links : throw new PluginException("This Metalink file lists no web (HTTP) downloads.");
        }
        catch (FormatException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }
}
