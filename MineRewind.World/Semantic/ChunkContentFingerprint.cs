using fNbt;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace MineRewind.World;

/// <summary>Version-gated semantic comparison. Exact payload identities remain the write/verification authority.</summary>
public sealed record ChunkContentFingerprint(string Blocks, string BlockEntities, string Biomes, string Other)
{
    internal const string MergeAlgorithmVersion = "minerewind/merge-content/1";
    public string MergeIdentity { get; init; } = "";
    public static ChunkContentFingerprint? Read(byte[] bytes, ChunkKey key, CancellationToken token = default)
        => Read(bytes, bytes.Length, key, token);
    internal static ChunkContentFingerprint? Read(byte[] bytes, int length, ChunkKey key, CancellationToken token = default)
        => ReadCore(bytes, length, key, token, validated: false);
    // Only RegionCodec may supply a payload whose complete framing and budgets it has checked.
    internal static ChunkContentFingerprint? ReadValidated(byte[] bytes, int length, ChunkKey key, CancellationToken token)
        => ReadCore(bytes, length, key, token, validated: true);
    private static ChunkContentFingerprint? ReadCore(byte[] bytes, int length, ChunkKey key, CancellationToken token, bool validated)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var input = new MemoryStream(bytes, 0, length, false);
            if (!validated)
            {
                var reader = new NbtReader(input);
                while (reader.ReadToFollowing())
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.Depth > 64 || reader.TagsRead > 100_000 || reader.HasLength && (reader.TagLength < 0 || reader.TagLength > 1_048_576))
                        return null;
                }
                input.Position = 0;
            }
            var file = new NbtFile(); file.LoadFromStream(input, NbtCompression.None);
            var root = file.RootTag;
            var version = root.Get<NbtInt>("DataVersion")?.Value;
            if (version is null || !SurfaceReader.SupportsVersion(version.Value) || root.Contains("Level")
                || root.Get<NbtInt>("xPos")?.Value != key.X || root.Get<NbtInt>("zPos")?.Value != key.Z
                || root.Get<NbtList>("sections") is not { } list || list.Count > 256) return null;
            var sections = list.Cast<NbtCompound>().OrderBy(s => unchecked((sbyte)(s.Get<NbtByte>("Y")?.Value ?? throw new InvalidDataException()))).ToArray();
            if (sections.Select(s => s.Get<NbtByte>("Y")!.Value).Distinct().Count() != sections.Length) return null;
            if (root.Contains("block_entities") && root["block_entities"] is not NbtList) return null;
            if (sections.Any(s => s.Contains("block_states") && s["block_states"] is not NbtCompound
                || s.Contains("biomes") && s["biomes"] is not NbtCompound)) return null;
            var blocks = Hash(w =>
            {
                Span<ushort> indices = stackalloc ushort[4096];
                using var encoded = new MemoryStream();
                using var encoder = new BinaryWriter(encoded, Encoding.UTF8, leaveOpen: true);
                Span<int> offsets = stackalloc int[257];
                var output = w.BaseStream as PooledHashWriteStream;
                foreach (var section in sections)
                {
                    token.ThrowIfCancellationRequested();
                    if (section.Get<NbtCompound>("block_states") is not { } states) continue;
                    var palette = states.Get<NbtList>("palette") ?? throw new InvalidDataException();
                    var names = palette.Select(p => BlockName(version.Value, p)).ToArray();
                    DecodeIndices(states, names.Length, indices, 4);
                    if (IsAllAir(names, indices)) continue;
                    w.Write(unchecked((sbyte)section.Get<NbtByte>("Y")!.Value));
                    if (output is not null && TryEncodePalette(names, encoder, encoded, offsets))
                        output.WritePalette(encoded.GetBuffer(), offsets, indices, token);
                    else
                        foreach (var i in indices) w.Write(names[i]);
                }
            }, buffered: true);
            var biomes = Hash(w =>
            {
                Span<ushort> indices = stackalloc ushort[64];
                foreach (var section in sections)
                {
                    token.ThrowIfCancellationRequested();
                    if (section.Get<NbtCompound>("biomes") is not { } states) continue;
                    var palette = states.Get<NbtList>("palette")?.Cast<NbtString>().Select(p => p.Value).ToArray() ?? throw new InvalidDataException();
                    w.Write(unchecked((sbyte)section.Get<NbtByte>("Y")!.Value));
                    DecodeIndices(states, palette.Length, indices, 1);
                    foreach (var i in indices) w.Write(palette[i]);
                }
            }, buffered: true);
            var blockEntities = Hash(w => { if (root["block_entities"] is { } value) WriteTag(w, value, token); });
            // Remove only the data represented above. Unknown fields remain visible in Other.
            string OtherHash(bool runtimeIndependent) => Hash(w =>
            {
                foreach (var tag in root.OrderBy(t => t.Name, StringComparer.Ordinal))
                {
                    if (tag.Name == "block_entities") continue;
                    if (runtimeIndependent && IsKnownRuntimeField(tag)) continue;
                    if (tag.Name != "sections") { WriteTag(w, tag, token); continue; }
                    w.Write("sections");
                    foreach (var section in sections)
                    {
                        var remaining = section.Where(t => t.Name is not ("Y" or "block_states" or "biomes")
                            && !(runtimeIndependent && t is NbtByteArray { Value.Length: 2048 } && t.Name is "BlockLight" or "SkyLight")).ToArray();
                        var extraStates = section.Get<NbtCompound>("block_states")?.Where(t => t.Name is not ("palette" or "data")).ToArray() ?? [];
                        var extraBiomes = section.Get<NbtCompound>("biomes")?.Where(t => t.Name is not ("palette" or "data")).ToArray() ?? [];
                        if (remaining.Length + extraStates.Length + extraBiomes.Length == 0) continue;
                        w.Write(unchecked((sbyte)section.Get<NbtByte>("Y")!.Value));
                        foreach (var tag2 in remaining.OrderBy(t => t.Name, StringComparer.Ordinal)) WriteTag(w, tag2, token);
                        w.Write("block_states"); foreach (var tag2 in extraStates.OrderBy(t => t.Name, StringComparer.Ordinal)) WriteTag(w, tag2, token);
                        w.Write("biomes"); foreach (var tag2 in extraBiomes.OrderBy(t => t.Name, StringComparer.Ordinal)) WriteTag(w, tag2, token);
                    }
                }
            });
            var other = OtherHash(false);
            var semanticOther = OtherHash(true);
            return new(blocks, blockEntities, biomes, other)
            {
                MergeIdentity = Hash(w =>
                {
                    w.Write(MergeAlgorithmVersion); w.Write(blocks); w.Write(blockEntities); w.Write(biomes); w.Write(semanticOther);
                })
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or NbtFormatException or InvalidCastException or ArgumentException or OverflowException or EndOfStreamException)
        { return null; }
    }
    private static bool IsKnownRuntimeField(NbtTag tag) => tag.Name switch
    {
        "LastUpdate" or "InhabitedTime" => tag is NbtLong,
        "isLightOn" => tag is NbtByte,
        "block_ticks" or "fluid_ticks" => tag is NbtList list && list.ListType is NbtTagType.Compound or NbtTagType.End,
        "Heightmaps" => tag is NbtCompound maps && maps.All(t => t is NbtLongArray
            && t.Name is "WORLD_SURFACE_WG" or "WORLD_SURFACE" or "OCEAN_FLOOR_WG" or "OCEAN_FLOOR" or "MOTION_BLOCKING" or "MOTION_BLOCKING_NO_LEAVES"),
        _ => false
    };
    private static string BlockName(int version, NbtTag tag)
    {
        if (version >= 5023 && tag is NbtString shorthand) return Validate(shorthand.Value);
        if (tag is not NbtCompound compound) throw new InvalidDataException();
        var nameKey = version >= 5023 ? (compound.Contains("id") ? "id" : "") : "Name";
        var propertiesKey = version >= 5023 ? "properties" : "Properties";
        if (compound.Any(t => t.Name != nameKey && t.Name != propertiesKey)) throw new InvalidDataException();
        var name = Validate(compound.Get<NbtString>(nameKey)?.Value);
        var properties = compound.Get<NbtCompound>(propertiesKey);
        if (compound.Contains(propertiesKey) && properties is null) throw new InvalidDataException();
        if (properties is null || properties.Count == 0) return name;
        // Length-delimited canonical data retains every state property, including modded ones.
        return name + "#" + Hash(w => { foreach (var p in properties.OrderBy(t => t.Name, StringComparer.Ordinal)) { w.Write(p.Name!); w.Write(((NbtString)p).Value); } });
        static string Validate(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 ? value : throw new InvalidDataException();
    }
    private static bool IsAllAir(string[] names, ReadOnlySpan<ushort> indices)
    {
        if (names.Length == 1) return names[0] == "minecraft:air";
        foreach (var index in indices)
            if (names[index] != "minecraft:air") return false;
        return true;
    }

    private static bool TryEncodePalette(string[] names, BinaryWriter encoder, MemoryStream encoded, Span<int> offsets)
    {
        // Bound the cache independently of the 4096 expanded blocks. BlockName's length
        // limit guarantees that BinaryWriter needs at most two bytes for each UTF-8 length.
        if (names.Length >= offsets.Length) return false;
        encoded.SetLength(0);
        offsets[0] = 0;
        for (var i = 0; i < names.Length; i++)
        {
            if (encoded.Length + Encoding.UTF8.GetByteCount(names[i]) + 2 > 64 * 1024) return false;
            encoder.Write(names[i]);
            offsets[i + 1] = (int)encoded.Length;
        }
        return true;
    }

    private static void DecodeIndices(NbtCompound states, int palette, Span<ushort> result, int minimumBits)
    {
        var count = result.Length;
        if (palette < 1 || palette > count) throw new InvalidDataException();
        if (palette == 1) { result.Clear(); return; }
        var bits = Math.Max(minimumBits, (int)Math.Ceiling(Math.Log2(palette))); var perLong = 64 / bits;
        var data = states.Get<NbtLongArray>("data")?.Value;
        if (data is null || data.Length != (count + perLong - 1) / perLong) throw new InvalidDataException();
        var mask = (1UL << bits) - 1;
        var offset = 0;
        foreach (var value in data)
        {
            var word = unchecked((ulong)value);
            var end = Math.Min(offset + perLong, count);
            while (offset < end)
            {
                var index = (int)(word & mask);
                if (index >= palette) throw new InvalidDataException();
                result[offset++] = (ushort)index;
                word >>= bits;
            }
        }
    }
    private static string Hash(Action<BinaryWriter> write, bool buffered = false)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using var buffer = buffered ? new PooledHashWriteStream(stream) : null;
        using var writer = new BinaryWriter(buffer ?? (Stream)stream, Encoding.UTF8, true);
        write(writer); writer.Flush(); stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }
    // Canonical bytes still come exclusively from BinaryWriter. Only their write granularity changes.
    private sealed class PooledHashWriteStream(Stream output) : Stream
    {
        private const int Capacity = 4096;
        private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(Capacity);
        private int _count;
        internal void WritePalette(byte[] encoded, ReadOnlySpan<int> offsets, ReadOnlySpan<ushort> indices,
            CancellationToken token)
        {
            // BlockName caps names at 512 characters plus a property digest, so one entry fits.
            foreach (var index in indices)
            {
                var start = offsets[index];
                var length = offsets[index + 1] - start;
                if (_count + length > Capacity)
                {
                    token.ThrowIfCancellationRequested();
                    FlushBuffer();
                }
                encoded.AsSpan(start, length).CopyTo(_buffer.AsSpan(_count, length));
                _count += length;
            }
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> value)
        {
            ObjectDisposedException.ThrowIf(_buffer is null, this);
            while (!value.IsEmpty)
            {
                var length = Math.Min(Capacity - _count, value.Length);
                value[..length].CopyTo(_buffer.AsSpan(_count)); _count += length; value = value[length..];
                if (_count == Capacity) FlushBuffer();
            }
        }
        public override void WriteByte(byte value)
        {
            ObjectDisposedException.ThrowIf(_buffer is null, this);
            _buffer[_count++] = value;
            if (_count == Capacity) FlushBuffer();
        }
        private void FlushBuffer()
        {
            if (_count == 0) return;
            output.Write(_buffer!, 0, _count); _count = 0;
        }
        public override void Flush() { ObjectDisposedException.ThrowIf(_buffer is null, this); FlushBuffer(); output.Flush(); }
        protected override void Dispose(bool disposing)
        {
            // Hash owns flushing/finalization; an exceptional write must only release its buffer.
            if (disposing && _buffer is { } buffer) { _buffer = null; ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            base.Dispose(disposing);
        }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => _buffer is not null;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    private static void WriteTag(BinaryWriter writer, NbtTag tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); writer.Write((byte)tag.TagType); writer.Write(tag.Name ?? "");
        switch (tag)
        {
            case NbtCompound c: writer.Write(c.Count); foreach (var t in c.OrderBy(t => t.Name, StringComparer.Ordinal)) WriteTag(writer, t, token); break;
            case NbtList l: writer.Write((byte)l.ListType); writer.Write(l.Count); foreach (var t in l) WriteTag(writer, t, token); break;
            case NbtByte b: writer.Write(b.Value); break;
            case NbtShort s: writer.Write(s.Value); break;
            case NbtInt i: writer.Write(i.Value); break;
            case NbtLong l: writer.Write(l.Value); break;
            case NbtFloat f: writer.Write(f.Value); break;
            case NbtDouble d: writer.Write(d.Value); break;
            case NbtString s: writer.Write(s.Value); break;
            case NbtByteArray b: writer.Write(b.Value.Length); writer.Write(b.Value); break;
            case NbtIntArray a: writer.Write(a.Value.Length); foreach (var i in a.Value) writer.Write(i); break;
            case NbtLongArray a: writer.Write(a.Value.Length); foreach (var i in a.Value) writer.Write(i); break;
            default: throw new InvalidDataException();
        }
    }
}
