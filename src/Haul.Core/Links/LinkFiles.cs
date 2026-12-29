using System.Text.Json;
using System.Text.RegularExpressions;

namespace Haul.Core.Links;

/// <summary>
/// Links to add, with what came with them. Anything left null is up to the user (or the defaults).
/// </summary>
/// <param name="Text">Text holding the links: a list, HTML, a message…</param>
/// <param name="Package">The package to put them in.</param>
/// <param name="Password">The archive password.</param>
/// <param name="Directory">The folder to save them in.</param>
/// <param name="AutoStart">Start downloading them once they're checked, without waiting in the link grabber.</param>
public sealed record LinkJob(string Text, string? Package = null, string? Password = null, string? Directory = null, bool? AutoStart = null)
{
    /// <summary>Links already worked out, with their names, sizes and checksums (from a Metalink file), added as they are.</summary>
    public IReadOnlyList<Plugins.ResolvedLink>? Links { get; init; }

    /// <summary>What worked <see cref="Links"/> out, shown with them.</summary>
    public string Via { get; init; } = "Metalink";
}

/// <summary>
/// Reads files that hold links: a plain list (.txt, .lst), a saved web page (.html), an Internet shortcut (.url),
/// or a .crawljob, the key=value (or JSON) format download managers use for folder watching:
/// <c>text=https://…</c>, <c>packageName=…</c>, <c>extractPasswords=["…"]</c>, <c>downloadFolder=…</c>,
/// <c>autoStart=TRUE</c>, with several jobs separated by blank lines. Also Metalink files (.meta4, .metalink).
/// </summary>
public static partial class LinkFiles
{
    /// <summary>Bigger files aren't link lists; they're left alone.</summary>
    public const long MaxSize = 4 << 20;

    private static readonly string[] Extensions = [".txt", ".lst", ".url", ".crawljob", ".html", ".htm", ".meta4", ".metalink"];

    public static bool IsLinkFile(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static IReadOnlyList<LinkJob> Read(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxSize)
        {
            throw new IOException($"{info.Name} is too big to be a list of links.");
        }

        if (Metalink.IsMetalinkName(path))
        {
            var data = File.ReadAllBytes(path);
            return MetalinkJob(info.Name, () => Metalink.Parse(data, data.Length, Metalink.PackageFor(info.Name)));
        }

        return Parse(info.Name, File.ReadAllText(path));
    }

    /// <exception cref="InvalidDataException">It isn't a Metalink file.</exception>
    private static IReadOnlyList<LinkJob> MetalinkJob(string fileName, Func<IReadOnlyList<Plugins.ResolvedLink>> parse)
    {
        try
        {
            var links = parse();
            return links.Count == 0 ? [] : [new LinkJob("", Metalink.PackageFor(fileName)) { Links = links }];
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"{fileName}: {ex.Message}", ex);
        }
    }

    public static IReadOnlyList<LinkJob> Parse(string fileName, string text)
    {
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".url":
                // [InternetShortcut]\nURL=https://…
                var url = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase));
                return url is null ? [] : [new LinkJob(url[4..])];

            case ".meta4" or ".metalink":
                return MetalinkJob(fileName, () => Metalink.Parse(text.TrimStart('﻿'), Metalink.PackageFor(fileName)));

            case ".crawljob":
                var trimmed = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
                return trimmed.StartsWith('[') || trimmed.StartsWith('{') ? ParseJson(trimmed) : ParseProperties(text);

            default:
                return string.IsNullOrWhiteSpace(text) ? [] : [new LinkJob(text)];
        }
    }

    private static List<LinkJob> ParseProperties(string text)
    {
        var jobs = new List<LinkJob>();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n').Append(""))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0)
            {
                // A blank line ends a job.
                if (fields.Count > 0)
                {
                    if (ToJob(fields.GetValueOrDefault("text"), fields.GetValueOrDefault("packageName"),
                        Passwords(fields.GetValueOrDefault("extractPasswords")), fields.GetValueOrDefault("downloadFolder"),
                        fields.GetValueOrDefault("autoStart")) is { } job)
                    {
                        jobs.Add(job);
                    }
                    fields.Clear();
                }
                continue;
            }

            if (line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals > 0)
            {
                var key = line[..equals].Trim();
                var value = line[(equals + 1)..].Trim();

                // Several text= lines add up.
                fields[key] = key.Equals("text", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue(key, out var earlier)
                    ? earlier + "\n" + value
                    : value;
            }
        }
        return jobs;
    }

    private static List<LinkJob> ParseJson(string text)
    {
        var jobs = new List<LinkJob>();
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var items = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToList()
                : [document.RootElement];
            foreach (var item in items.Where(i => i.ValueKind == JsonValueKind.Object))
            {
                string? Get(string name)
                {
                    foreach (var property in item.EnumerateObject())
                    {
                        if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        {
                            return property.Value.ValueKind switch
                            {
                                JsonValueKind.String => property.Value.GetString(),
                                JsonValueKind.True => "true",
                                JsonValueKind.False => "false",
                                JsonValueKind.Array => property.Value.GetRawText(),
                                _ => null,
                            };
                        }
                    }
                    return null;
                }

                if (ToJob(Get("text"), Get("packageName"), Passwords(Get("extractPasswords")), Get("downloadFolder"), Get("autoStart")) is { } job)
                {
                    jobs.Add(job);
                }
            }
        }
        catch (JsonException)
        {
            // Not valid JSON after all: nothing to add.
        }
        return jobs;
    }

    private static LinkJob? ToJob(string? text, string? package, string? password, string? folder, string? autoStart)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Only a full path counts; a relative one would depend on where Haul happens to run.
        var directory = !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) ? Path.GetFullPath(folder) : null;
        return new LinkJob(
            text,
            string.IsNullOrWhiteSpace(package) ? null : package.Trim(),
            password,
            directory,
            autoStart?.Trim().ToLowerInvariant() switch
            {
                "true" or "yes" or "1" => true,
                "false" or "no" or "0" => false,
                _ => null,
            });
    }

    /// <summary>The first password of <c>["a","b"]</c>, or the value itself.</summary>
    private static string? Passwords(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        if (value.StartsWith('['))
        {
            var first = QuotedRegex().Match(value);
            return first.Success && first.Groups[1].Value.Length > 0 ? Regex.Unescape(first.Groups[1].Value) : null;
        }
        return value;
    }

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial Regex QuotedRegex();
}
