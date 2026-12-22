using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace AuditManager;

/// <summary>
/// Stack bytes shared between the stacks that have the same ones. A written book or a full chest is tens of KB and is
/// logged again every time it is moved, so each distinct one is stored once in <c>blobs</c>, compressed, and stacks
/// keep its id (their blob column is left empty). Bytes too short to gain from it stay on the stack.
/// </summary>
internal static class StackBlobs
{
    /// <summary>Shorter bytes stay on the stack: a shared row and its index entries would take as much as they do.</summary>
    public const int MinSharedBytes = 32;

    /// <summary>
    /// The two columns <see cref="Read"/> reads: a stack's bytes, shared or its own, and whether they are packed. For a
    /// query that has the stacks as <c>s</c>.
    /// </summary>
    public const string Columns = "IFNULL((SELECT bytes FROM blobs WHERE id = s.blob_id), s.blob), s.blob_id IS NOT NULL";

    // The first byte of packed bytes says how the rest is stored
    private const byte Plain = 0, Brotli = 1;
    // Plain, or Brotli and the unpacked length
    private const int BrotliHeader = 1 + sizeof(int);
    private const int Quality = 5, Window = 22;

    /// <summary>The bytes of a stack, exactly as they were logged, from <see cref="Columns"/> starting at <paramref name="column"/>.</summary>
    public static byte[] Read(SqliteDataReader reader, int column)
    {
        var bytes = (byte[])reader.GetValue(column);
        return reader.GetInt32(column + 1) != 0 ? Unpack(bytes) : bytes;
    }

    /// <summary>What equal bytes are looked up by. Different bytes may share one, so a match is compared in full.</summary>
    public static long HashOf(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }

    public static byte[] Pack(byte[] bytes)
    {
        // Only worth it when it comes out smaller than the bytes with their one-byte header
        var buffer = new byte[bytes.Length + 1];
        if (buffer.Length > BrotliHeader
            && BrotliEncoder.TryCompress(bytes, buffer.AsSpan(BrotliHeader), out int written, Quality, Window)
            && BrotliHeader + written < buffer.Length)
        {
            buffer[0] = Brotli;
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), bytes.Length);
            Array.Resize(ref buffer, BrotliHeader + written);
            return buffer;
        }
        buffer[0] = Plain;
        bytes.CopyTo(buffer, 1);
        return buffer;
    }

    public static byte[] Unpack(byte[] packed)
    {
        // The stack's shared bytes are missing: like one stored without bytes
        if (packed.Length == 0) return packed;
        if (packed[0] == Plain) return packed.AsSpan(1).ToArray();
        if (packed[0] != Brotli || packed.Length < BrotliHeader) throw new InvalidDataException("Unknown format of stored item data.");
        var bytes = new byte[BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(1))];
        if (!BrotliDecoder.TryDecompress(packed.AsSpan(BrotliHeader), bytes, out int written) || written != bytes.Length)
            throw new InvalidDataException("Stored item data is damaged.");
        return bytes;
    }
}
