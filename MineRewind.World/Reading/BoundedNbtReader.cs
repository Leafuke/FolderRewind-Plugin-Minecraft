using System.IO.Compression;
using fNbt;

namespace MineRewind.World;

internal sealed record NbtReadLimits(int InputBytes, int DecodedBytes, int MaxDepth = 64, int MaxTagCount = 100_000)
{
    internal static NbtReadLimits Display { get; } = new(16 * 1024 * 1024, 16 * 1024 * 1024);
    internal static NbtReadLimits WorldDetails { get; } = Display with { MaxDepth = 128, MaxTagCount = 250_000 };
    internal static NbtReadLimits Preservation { get; } = new(64 * 1024 * 1024, 64 * 1024 * 1024);
}

internal enum NbtReadLimit
{
    InputBytes,
    DecodedBytes,
    Depth,
    TagCount,
    CollectionLength
}

internal sealed class NbtReadLimitException(NbtReadLimit kind, int limit)
    : IOException($"NBT {kind} exceeds its limit of {limit}.")
{
    internal NbtReadLimit Kind { get; } = kind;
    internal int Limit { get; } = limit;
}

/// <summary>Validates before allocating tag arrays. Neither compression nor object parsing can bypass cancellation.</summary>
internal static class BoundedNbtReader
{
    private const int MaxCollectionLength = 1_048_576;

    internal static NbtFile Read(Stream source, NbtReadLimits limits, CancellationToken token, TagSelector? selector = null)
    {
        var encoded = ReadBytes(source, limits.InputBytes, NbtReadLimit.InputBytes, token);
        using var input = new MemoryStream(encoded, writable: false);
        using Stream decoded = encoded.Length >= 2 && encoded[0] == 0x1f && encoded[1] == 0x8b
            ? new GZipStream(input, CompressionMode.Decompress)
            : encoded.Length > 0 && encoded[0] == 0x78 ? new ZLibStream(input, CompressionMode.Decompress) : input;
        var bytes = ReadBytes(decoded, limits.DecodedBytes, NbtReadLimit.DecodedBytes, token);
        using var checkedInput = new CancellationStream(bytes, token);
        var reader = new NbtReader(checkedInput);
        while (reader.ReadToFollowing())
        {
            token.ThrowIfCancellationRequested();
            if (reader.Depth > limits.MaxDepth) throw new NbtReadLimitException(NbtReadLimit.Depth, limits.MaxDepth);
            if (reader.TagsRead > limits.MaxTagCount) throw new NbtReadLimitException(NbtReadLimit.TagCount, limits.MaxTagCount);
            if (reader.HasLength)
            {
                if (reader.TagLength < 0) throw new InvalidDataException("Invalid NBT collection length.");
                if (reader.TagLength > MaxCollectionLength)
                    throw new NbtReadLimitException(NbtReadLimit.CollectionLength, MaxCollectionLength);
            }
        }
        checkedInput.Position = 0;
        var result = new NbtFile();
        result.LoadFromStream(checkedInput, NbtCompression.None,
            tag => { token.ThrowIfCancellationRequested(); return selector?.Invoke(tag) ?? true; });
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static byte[] ReadBytes(Stream source, int maximum, NbtReadLimit kind, CancellationToken token)
    {
        using var result = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            count = source.Read(buffer, 0, Math.Min(buffer.Length, maximum - checked((int)result.Length) + 1));
            if (count == 0) return result.ToArray();
            if (result.Length + count > maximum) throw new NbtReadLimitException(kind, maximum);
            result.Write(buffer, 0, count);
        }
    }
    private sealed class CancellationStream(byte[] bytes, CancellationToken token) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) { token.ThrowIfCancellationRequested(); return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { token.ThrowIfCancellationRequested(); return base.Read(buffer); }
        public override int ReadByte() { token.ThrowIfCancellationRequested(); return base.ReadByte(); }
        public override long Seek(long offset, SeekOrigin origin) { token.ThrowIfCancellationRequested(); return base.Seek(offset, origin); }
    }
}
