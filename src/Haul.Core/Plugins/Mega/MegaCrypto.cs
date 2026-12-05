using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Downloads;

namespace Haul.Core.Plugins.Mega;

/// <summary>
/// A MEGA file's key, as a link carries it (32 bytes, base64url): the AES-128 key is its two halves XORed, followed
/// by the 8-byte counter nonce and the 8-byte MAC the finished file must give.
/// </summary>
public sealed class MegaFileKey
{
    public MegaFileKey(byte[] raw)
    {
        if (raw.Length != 32)
        {
            throw new ArgumentException("A MEGA file key is 32 bytes.", nameof(raw));
        }
        Raw = raw;
        AesKey = new byte[16];
        for (var i = 0; i < 16; i++)
        {
            AesKey[i] = (byte)(raw[i] ^ raw[i + 16]);
        }
        Nonce = raw[16..24];
        MetaMac = raw[24..32];
    }

    public byte[] Raw { get; }

    public byte[] AesKey { get; }

    public byte[] Nonce { get; }

    public byte[] MetaMac { get; }
}

public static class MegaCrypto
{
    public static byte[] FromBase64Url(string text)
    {
        var s = text.Trim().Replace('-', '+').Replace('_', '/').Replace(",", "");
        s += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(s);
    }

    public static string ToBase64Url(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Decrypts a node's key (16 bytes for a folder, 32 for a file) with the key of the share it's in.</summary>
    public static byte[] DecryptKey(byte[] encrypted, byte[] shareKey)
    {
        using var aes = Aes.Create();
        aes.Key = shareKey;
        return aes.DecryptEcb(encrypted, PaddingMode.None);
    }

    public static byte[] EncryptKey(byte[] key, byte[] shareKey)
    {
        using var aes = Aes.Create();
        aes.Key = shareKey;
        return aes.EncryptEcb(key, PaddingMode.None);
    }

    /// <summary>The name in a node's attributes ("MEGA{"n":"…"}", AES-CBC with a zero IV); null when the key is wrong.</summary>
    public static string? DecryptName(string attributes, byte[] aesKey)
    {
        byte[] data;
        try
        {
            data = FromBase64Url(attributes);
        }
        catch (FormatException)
        {
            return null;
        }
        if (data.Length == 0 || data.Length % 16 != 0)
        {
            return null;
        }

        using var aes = Aes.Create();
        aes.Key = aesKey;
        var plain = Encoding.UTF8.GetString(aes.DecryptCbc(data, new byte[16], PaddingMode.None)).TrimEnd('\0');
        if (!plain.StartsWith("MEGA{", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(plain[4..]);
            return json.RootElement.TryGetProperty("n", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string EncryptName(string name, byte[] aesKey)
    {
        var bytes = Encoding.UTF8.GetBytes("MEGA" + new System.Text.Json.Nodes.JsonObject { ["n"] = name }.ToJsonString());
        var padded = new byte[(bytes.Length + 15) / 16 * 16];
        bytes.CopyTo(padded, 0);
        using var aes = Aes.Create();
        aes.Key = aesKey;
        return ToBase64Url(aes.EncryptCbc(padded, new byte[16], PaddingMode.None));
    }

    /// <summary>
    /// The chunks MEGA computes a file's MAC over: 128 KB, 256 KB … up to 1 MB, then 1 MB each, the last one
    /// whatever is left.
    /// </summary>
    public static IEnumerable<(long Start, int Length)> Chunks(long size)
    {
        long position = 0;
        for (var i = 1; position < size; i++)
        {
            var length = (int)Math.Min(Math.Min(i, 8) * 0x20000L, size - position);
            yield return (position, length);
            position += length;
        }
    }

    /// <summary>
    /// The file's MAC as MEGA computes it: a CBC-MAC of each chunk (starting from the nonce twice), the chunk MACs
    /// chained through AES, then folded to 8 bytes.
    /// </summary>
    public static async Task<byte[]> ComputeMacAsync(Stream data, long size, MegaFileKey key, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var aes = Aes.Create();
        aes.Key = key.AesKey;
        var chunkIv = new byte[16];
        key.Nonce.CopyTo(chunkIv, 0);
        key.Nonce.CopyTo(chunkIv, 8);

        var accumulated = new byte[16];
        var buffer = ArrayPool<byte>.Shared.Rent(0x100000 + 16);
        var cipher = ArrayPool<byte>.Shared.Rent(0x100000 + 16);
        try
        {
            foreach (var (start, length) in Chunks(size))
            {
                await data.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                var padded = (length + 15) / 16 * 16;
                Array.Clear(buffer, length, padded - length);
                aes.EncryptCbc(buffer.AsSpan(0, padded), chunkIv, cipher.AsSpan(0, padded), PaddingMode.None);

                for (var i = 0; i < 16; i++)
                {
                    accumulated[i] ^= cipher[padded - 16 + i];
                }
                aes.EncryptEcb(accumulated, accumulated, PaddingMode.None);
                progress?.Report(size == 0 ? 1 : (double)(start + length) / size);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(cipher);
        }

        var mac = new byte[8];
        for (var i = 0; i < 4; i++)
        {
            mac[i] = (byte)(accumulated[i] ^ accumulated[i + 4]);
            mac[i + 4] = (byte)(accumulated[i + 8] ^ accumulated[i + 12]);
        }
        return mac;
    }
}

/// <summary>
/// MEGA's AES-128-CTR: the counter block is the 8-byte nonce followed by the block number (big-endian), so any
/// piece of the file can be decrypted on its own. Encrypting and decrypting are the same operation.
/// </summary>
public sealed class MegaCtrDecoder(MegaFileKey key) : IStreamDecoder
{
    private const int BatchBlocks = 4096;

    public void Decode(long offset, Span<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        // Aes objects aren't safe to share between the connections writing at once.
        using var aes = Aes.Create();
        aes.Key = key.AesKey;
        var counters = ArrayPool<byte>.Shared.Rent(BatchBlocks * 16);
        try
        {
            var block = offset / 16;
            var skip = (int)(offset % 16);
            var done = 0;
            while (done < data.Length)
            {
                var blocks = (int)Math.Min(BatchBlocks, (skip + data.Length - done + 15) / 16);
                var stream = counters.AsSpan(0, blocks * 16);
                for (var b = 0; b < blocks; b++)
                {
                    var counter = stream.Slice(b * 16, 16);
                    key.Nonce.CopyTo(counter);
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter[8..], block + b);
                }
                aes.EncryptEcb(stream, stream, PaddingMode.None);

                var count = Math.Min(blocks * 16 - skip, data.Length - done);
                var target = data.Slice(done, count);
                var keystream = stream.Slice(skip, count);
                var i = 0;
                if (System.Numerics.Vector.IsHardwareAccelerated)
                {
                    var width = System.Numerics.Vector<byte>.Count;
                    for (; i <= count - width; i += width)
                    {
                        (new System.Numerics.Vector<byte>(target[i..]) ^ new System.Numerics.Vector<byte>(keystream[i..])).CopyTo(target[i..]);
                    }
                }
                for (; i < count; i++)
                {
                    target[i] ^= keystream[i];
                }

                done += count;
                block += blocks;
                skip = 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(counters);
        }
    }
}
