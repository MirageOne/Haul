using System.Buffers;
using System.Security.Cryptography;

namespace Haul.Core.Checksums;

/// <summary>Hashes a file with one of the algorithms checksum files use.</summary>
public static class FileHash
{
    /// <summary>Returns the lowercase hex hash. <paramref name="progress"/> gets 0..1.</summary>
    public static async Task<string> ComputeAsync(string path, string algorithm, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        using var hash = Create(algorithm);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            var length = stream.Length;
            long done = 0;
            var lastReport = 0.0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.Append(buffer.AsSpan(0, read));
                done += read;
                if (progress is not null && length > 0 && (double)done / length - lastReport >= 0.01)
                {
                    lastReport = (double)done / length;
                    progress.Report(lastReport);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>"sha256:ab12…" (or a bare SHA-256) → its parts.</summary>
    public static (string Algorithm, string Hash) Split(string expected)
    {
        var parts = expected.Split(':', 2);
        return parts.Length == 2 ? (parts[0].Trim().ToLowerInvariant(), parts[1].Trim()) : ("sha256", parts[0].Trim());
    }

    private static Hasher Create(string algorithm) => algorithm.ToLowerInvariant() switch
    {
        "crc32" => new Crc32Hasher(),
        "md5" => new IncrementalHasher(HashAlgorithmName.MD5),
        "sha1" => new IncrementalHasher(HashAlgorithmName.SHA1),
        "sha512" => new IncrementalHasher(HashAlgorithmName.SHA512),
        "sha256" => new IncrementalHasher(HashAlgorithmName.SHA256),
        _ => throw new NotSupportedException($"Unknown checksum type {algorithm}."),
    };

    private abstract class Hasher : IDisposable
    {
        public abstract void Append(ReadOnlySpan<byte> data);

        public abstract byte[] GetHashAndReset();

        public virtual void Dispose()
        {
        }
    }

    private sealed class IncrementalHasher(HashAlgorithmName name) : Hasher
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(name);

        public override void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);

        public override byte[] GetHashAndReset() => _hash.GetHashAndReset();

        public override void Dispose() => _hash.Dispose();
    }

    /// <summary>CRC-32 (IEEE 802.3), as .sfv files use it.</summary>
    private sealed class Crc32Hasher : Hasher
    {
        private static readonly uint[] Table = BuildTable();
        private uint _crc = 0xFFFFFFFF;

        public override void Append(ReadOnlySpan<byte> data)
        {
            var crc = _crc;
            foreach (var b in data)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            _crc = crc;
        }

        public override byte[] GetHashAndReset()
        {
            var value = ~_crc;
            _crc = 0xFFFFFFFF;
            return [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                }
                table[i] = c;
            }
            return table;
        }
    }
}
