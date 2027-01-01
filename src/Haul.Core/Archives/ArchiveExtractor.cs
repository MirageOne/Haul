using System.Formats.Tar;
using System.IO.Compression;
using Haul.Core.Util;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Haul.Core.Archives;

/// <summary>None of the known passwords opens the archive.</summary>
public sealed class ArchivePasswordException(string message) : Exception(message);

/// <summary>The archive cannot be extracted: parts are missing, it is damaged or unsupported.</summary>
public sealed class ArchiveDamagedException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="OutputPath">The extracted file, or the folder holding the extracted files.</param>
/// <param name="Password">The password that opened the archive; null if it had none.</param>
public sealed record ExtractResult(string OutputPath, string? Password, int Files);

/// <summary>
/// Extracts zip, RAR (2 to 5), 7z and tar archives, including multi-part sets and encrypted ones.
/// <list type="bullet">
/// <item>Works in a hidden folder next to the archive and moves the result into place at the end,
/// so an interrupted run never leaves half an output behind.</item>
/// <item>An archive holding a single file or folder is not wrapped in another folder.</item>
/// <item>Entry names can never write outside the output folder ("zip slip"), and links are skipped.</item>
/// <item>An archive that only wraps another archive (a .tar inside a .gz, a .rar inside a .zip) is
/// unpacked too.</item>
/// </list>
/// </summary>
public static class ArchiveExtractor
{
    private const int MaxNesting = 2;
    private const int BufferSize = 1 << 20;

    /// <summary>The hidden working folder for an archive set; left over only if extraction was interrupted.</summary>
    public static string WorkFolderFor(string firstVolume)
    {
        var name = ArchiveNames.Parse(Path.GetFileName(firstVolume))?.BaseName ?? Path.GetFileNameWithoutExtension(firstVolume);
        return Path.Combine(Path.GetDirectoryName(firstVolume)!, $".{FileNames.Sanitize(name, "archive")}.haulextract");
    }

    /// <param name="volumes">All volumes of the set, in reading order (see <see cref="ArchiveNames.FindVolumes"/>).</param>
    /// <param name="passwords">Passwords to try when the archive is encrypted, in order.</param>
    /// <param name="progress">Fraction done, 0 to 1.</param>
    public static Task<ExtractResult> ExtractAsync(
        IReadOnlyList<string> volumes,
        IEnumerable<string> passwords,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(volumes.Count);
        var candidates = passwords.Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
        return Task.Run(() => Extract(volumes, candidates, progress, cancellationToken, depth: 0, outputName: null), cancellationToken);
    }

    /// <param name="outputName">Folder name for several files; the archive's own name when null.</param>
    private static ExtractResult Extract(IReadOnlyList<string> volumes, List<string> passwords, IProgress<double>? progress, CancellationToken ct, int depth, string? outputName)
    {
        var first = volumes[0];
        var name = ArchiveNames.Parse(Path.GetFileName(first));
        var directory = Path.GetDirectoryName(first)!;

        if (volumes.Count > 1 && ArchiveNames.HasGaps(volumes))
        {
            throw new ArchiveDamagedException("Some parts of this archive are missing.");
        }

        var work = WorkFolderFor(first);
        DeleteFolder(work);
        var info = Directory.CreateDirectory(work);
        info.Attributes |= FileAttributes.Hidden;

        string? password = null;
        int files;
        try
        {
            if (name?.Format is ArchiveFormat.Tar or ArchiveFormat.TarGz)
            {
                files = ExtractTar(first, name.Format == ArchiveFormat.TarGz, work, progress, ct);
            }
            else
            {
                password = FindPassword(volumes, passwords, ct);
                files = ExtractArchive(volumes, password, work, progress, ct);
            }

            // What comes out of a download is a download too: Windows should be as careful with it.
            InternetMark.CopyToFolder(first, work);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            DeleteFolder(work);
            throw;
        }

        var baseName = outputName ?? FileNames.Sanitize(name?.BaseName ?? Path.GetFileNameWithoutExtension(first), "archive");
        var output = MoveIntoPlace(work, directory, baseName);
        progress?.Report(1);

        // An archive that only wraps another archive: unpack that as well.
        if (depth < MaxNesting && File.Exists(output) && ArchiveNames.Parse(Path.GetFileName(output)) is { } inner
            && !Path.GetFileName(output).Equals(Path.GetFileName(first), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                // Named after the archive that was downloaded, not the one inside it.
                var nested = Extract([output], password is null ? passwords : [password, .. passwords], progress, ct, depth + 1, baseName);
                File.Delete(output);
                return nested with { Password = password ?? nested.Password };
            }
            catch (OperationCanceledException)
            {
                File.Delete(output); // only half the work: it comes out of the outer archive again next time
                throw;
            }
            catch (Exception)
            {
                // Keep the inner archive as the result; it is still a valid file.
            }
        }

        return new ExtractResult(output, password, files);
    }

    /// <summary>Opens the archive with no password, then each password in turn; returns the one that works.</summary>
    private static string? FindPassword(IReadOnlyList<string> volumes, List<string> passwords, CancellationToken ct)
    {
        try
        {
            using var archive = Open(volumes, null);
            EnsureComplete(archive);
            if (!archive.Entries.Any(e => e.IsEncrypted))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            // Encrypted file names: nothing can be read without the password.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Damaged(ex, volumes.Count);
        }

        foreach (var password in passwords)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var archive = Open(volumes, password);
                TestPassword(archive, ct);
                return password;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A wrong password shows up as a decryption, format or checksum error.
            }
        }

        throw new ArchivePasswordException(passwords.Count == 0
            ? "This archive is protected with a password."
            : "This archive is protected with a password, and none of the saved passwords open it.");
    }

    /// <summary>Decodes one small entry: a wrong password fails here without extracting everything.</summary>
    private static void TestPassword(IArchive archive, CancellationToken ct)
    {
        if (ReadsSequentially(archive))
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                if (!reader.Entry.IsDirectory)
                {
                    using var entry = reader.OpenEntryStream();
                    Drain(entry, ct);
                    return;
                }
            }
            return;
        }

        var smallest = archive.Entries.Where(e => !e.IsDirectory && e.IsEncrypted).MinBy(e => e.Size);
        if (smallest is not null)
        {
            using var entry = smallest.OpenEntryStream();
            Drain(entry, ct);
        }
    }

    private static int ExtractArchive(IReadOnlyList<string> volumes, string? password, string root, IProgress<double>? progress, CancellationToken ct)
    {
        IArchive archive;
        try
        {
            archive = Open(volumes, password);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Damaged(ex, volumes.Count);
        }

        using (archive)
        {
            EnsureComplete(archive);
            var total = Math.Max(1, archive.Entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size)));
            long done = 0;
            var files = 0;
            void Advance(long bytes)
            {
                done += bytes;
                progress?.Report(Math.Min(0.99, (double)done / total));
            }

            try
            {
                if (ReadsSequentially(archive))
                {
                    // Solid archives and 7z: one pass through the data, in order.
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = reader.Entry;
                        if (Write(root, entry, () => reader.OpenEntryStream(), Advance, ct))
                        {
                            files++;
                        }
                    }
                }
                else
                {
                    foreach (var entry in archive.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Write(root, entry, entry.OpenEntryStream, Advance, ct))
                        {
                            files++;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SharpCompressException or InvalidDataException or InvalidOperationException or IndexOutOfRangeException or ArgumentException)
            {
                throw Damaged(ex, volumes.Count);
            }

            return files;
        }
    }

    /// <summary>Writes one entry below <paramref name="root"/>. Returns whether a file was written.</summary>
    private static bool Write(string root, IEntry entry, Func<Stream> open, Action<long> advance, CancellationToken ct)
    {
        var target = SafePath(root, entry.Key);
        if (target is null || !string.IsNullOrEmpty(entry.LinkTarget))
        {
            return false; // unusable name, or a link (which could point anywhere)
        }

        if (entry.IsDirectory)
        {
            Directory.CreateDirectory(target);
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using (var source = open())
        using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan))
        {
            var buffer = new byte[BufferSize];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                file.Write(buffer, 0, read);
                advance(read);
            }
        }

        if (entry.LastModifiedTime is { } modified)
        {
            try
            {
                File.SetLastWriteTime(target, modified);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
            }
        }

        return true;
    }

    /// <summary>
    /// The path for an entry name inside <paramref name="root"/>, or null if it has no usable name.
    /// "..", drive letters and leading slashes are dropped, so the result is always inside the root.
    /// </summary>
    internal static string? SafePath(string root, string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var parts = key.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not ".." && !p.EndsWith(':'))
            .Select(p => FileNames.Sanitize(p, "_"))
            .ToArray();
        if (parts.Length == 0)
        {
            return null;
        }

        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine([rootFull, .. parts]));
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static int ExtractTar(string path, bool gzip, string root, IProgress<double>? progress, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        using var counted = new ProgressStream(file, progress, ct);
        using Stream source = gzip ? new GZipStream(counted, CompressionMode.Decompress) : counted;
        using var reader = new TarReader(source);

        var files = 0;
        try
        {
            while (reader.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                var target = SafePath(root, entry.Name);
                if (target is null)
                {
                    continue;
                }

                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(target);
                        break;
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        entry.ExtractToFile(target, overwrite: true);
                        files++;
                        break;
                    default:
                        break; // links, devices: skipped
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            throw new ArchiveDamagedException("The archive is damaged or not a supported format.", ex);
        }

        return files;
    }

    /// <summary>
    /// Moves the extracted files from the working folder to <paramref name="directory"/>. One file or one
    /// folder is moved as it is; several go into a folder named after the archive.
    /// </summary>
    private static string MoveIntoPlace(string work, string directory, string baseName)
    {
        var children = Directory.EnumerateFileSystemEntries(work).Take(2).ToList();
        if (children.Count == 1)
        {
            var child = children[0];
            string dest;
            if (File.Exists(child))
            {
                dest = Path.Combine(directory, FileNames.MakeUnique(directory, Path.GetFileName(child)));
                File.Move(child, dest);
            }
            else
            {
                dest = Path.Combine(directory, UniqueFolder(directory, Path.GetFileName(child)));
                Directory.Move(child, dest);
            }
            DeleteFolder(work);
            return dest;
        }

        var folder = Path.Combine(directory, UniqueFolder(directory, baseName));
        Directory.Move(work, folder);
        new DirectoryInfo(folder).Attributes &= ~FileAttributes.Hidden;
        return folder;
    }

    private static string UniqueFolder(string directory, string name)
    {
        var candidate = name;
        for (var i = 2; Directory.Exists(Path.Combine(directory, candidate)) || File.Exists(Path.Combine(directory, candidate)); i++)
        {
            candidate = $"{name} ({i})";
        }
        return candidate;
    }

    private static IArchive Open(IReadOnlyList<string> volumes, string? password)
    {
        var options = new ReaderOptions { Password = password, LeaveStreamOpen = false };
        return volumes.Count == 1
            ? ArchiveFactory.OpenArchive(new FileInfo(volumes[0]), options)
            : ArchiveFactory.OpenArchive(volumes.Select(v => new FileInfo(v)).ToList(), options);
    }

    /// <summary>A multi-part archive whose later parts are not there.</summary>
    private static void EnsureComplete(IArchive archive)
    {
        if (!archive.IsComplete)
        {
            throw new ArchiveDamagedException("Some parts of this archive are missing.");
        }
    }

    private static bool ReadsSequentially(IArchive archive) => archive.IsSolid || archive.Type == ArchiveType.SevenZip;

    private static ArchiveDamagedException Damaged(Exception ex, int volumes) => ex switch
    {
        ArchiveDamagedException d => d,
        IncompleteArchiveException or MultiVolumeExtractionException or MultipartStreamRequiredException
            => new ArchiveDamagedException("Some parts of this archive are missing.", ex),
        CryptographicException or System.Security.Cryptography.CryptographicException => new ArchiveDamagedException("The archive could not be decrypted.", ex),
        _ when volumes > 1 => new ArchiveDamagedException("The archive is damaged, or some of its parts are missing.", ex),
        _ => new ArchiveDamagedException("The archive is damaged or not a supported format.", ex),
    };

    private static void Drain(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (stream.Read(buffer, 0, buffer.Length) > 0)
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    private static void DeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Reports how far through the underlying file reading has got.</summary>
    /// <summary>Reports how far a file was read, and stops in the middle of a large entry when cancelled.</summary>
    private sealed class ProgressStream(Stream inner, IProgress<double>? progress, CancellationToken ct) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            var read = inner.Read(buffer, offset, count);
            if (inner.Length > 0)
            {
                progress?.Report(Math.Min(0.99, (double)inner.Position / inner.Length));
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
