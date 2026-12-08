using System.Security.Cryptography;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using MineRewind.World;
using MineRewind.World.Semantic;

namespace MineRewind;

internal static class MinecraftTerrainTransfer
{
    private sealed record Component(string Path, RegionAddress Address, MergeRegionIndex? Source, MergeRegionIndex? Target)
    {
        public Dictionary<int, MergeChunk> SourceSlots { get; } = Source?.Chunks.ToDictionary(c => c.Slot) ?? [];
        public Dictionary<int, MergeChunk> TargetSlots { get; } = Target?.Chunks.ToDictionary(c => c.Slot) ?? [];
    }
    private sealed record Prepared(SpatialTransferGroup Plan, Component[] Components);
    private sealed class DecodeBudget
    {
        private long _remaining = 512L * 1024 * 1024;
        public void Charge(int bytes)
        {
            if ((_remaining -= bytes) < 0) throw new InvalidDataException("Decoded region group exceeds the transfer budget.");
        }
    }

    internal static async Task<SpatialTransferPlan> PlanAsync(SpatialTransferRequest request, string policy, CancellationToken token)
    {
        var regions = SelectRegions(request, policy, token, out int version);
        var groups = new List<SpatialTransferGroup>(regions.Count);
        foreach (var region in regions)
            groups.Add((await PrepareAsync(request, region.Key, region.Value, version, token).ConfigureAwait(false)).Plan);
        return new(groups);
    }

    private static Dictionary<RegionKey, Dictionary<ChunkKey, bool>> SelectRegions(SpatialTransferRequest r, string policy,
        CancellationToken token, out int version)
    {
        token.ThrowIfCancellationRequested();
        if (r.OperationId == Guid.Empty || r.PolicyVersion != policy || string.IsNullOrWhiteSpace(r.Source.Identity)
            || string.IsNullOrWhiteSpace(r.Target.Identity) || r.Source.Identity == r.Target.Identity
            || !MinecraftSavesPlugin.TryGetTransferVersion(r.Source.World.Compatibility, out version)
            || r.Target.World.Compatibility != r.Source.World.Compatibility
            || r.Source.World.LayerId != MinecraftPathGrammar.Overworld || r.Target.World.LayerId != r.Source.World.LayerId)
            throw new InvalidDataException("Incompatible transfer inputs or policy.");
        var maxCells = Math.Min(65536, r.MaximumCells);
        var maxGroups = Math.Min(64, r.MaximumGroups);
        if (r.Selections.Count > 128 || maxCells <= 0 || maxGroups <= 0) throw new InvalidDataException("Selection budget exceeded.");
        var groups = new Dictionary<RegionKey, Dictionary<ChunkKey, bool>>();
        var count = 0;
        foreach (var selection in r.Selections)
        {
            var b = selection.Bounds;
            if (!new[] { b.MinX, b.MinY, b.MaxX, b.MaxY }.All(v => double.IsFinite(v) && Math.Abs(v) <= 30_000_512)
                || b.MinX >= b.MaxX || b.MinY >= b.MaxY) throw new InvalidDataException("Invalid selection bounds.");
            int minX = (int)Math.Floor(b.MinX / 16), minZ = (int)Math.Floor(b.MinY / 16);
            int endX = (int)Math.Ceiling(b.MaxX / 16), endZ = (int)Math.Ceiling(b.MaxY / 16);
            if ((long)(endX - minX) * (endZ - minZ) > maxCells) throw new InvalidDataException("Selection budget exceeded.");
            for (var z = minZ; z < endZ; z++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = minX; x < endX; x++)
                {
                    var key = new ChunkKey(x, z);
                    if (!groups.TryGetValue(key.Region, out var cells))
                    {
                        if (groups.Count >= maxGroups) throw new InvalidDataException("Region budget exceeded.");
                        groups.Add(key.Region, cells = []);
                    }
                    if (cells.TryAdd(key, selection.UseSourceForOverlap))
                    {
                        if (++count > maxCells) throw new InvalidDataException("Cell budget exceeded.");
                    }
                    else cells[key] = selection.UseSourceForOverlap;
                }
            }
        }
        return groups;
    }

    private static async Task<Prepared> PrepareAsync(SpatialTransferRequest request, RegionKey key, Dictionary<ChunkKey, bool> selection,
        int version, CancellationToken token)
    {
        bool Supported(MergeChunk? chunk) => chunk is null || chunk.HasTransferLayout && chunk.DataVersion == version;
        var prefix = WorldLayoutReader.BuiltInFamily(version) == WorldLayoutFamily.Namespaced ? "dimensions/minecraft/overworld/" : "";
        var budget = new DecodeBudget();
        var terrain = await ReadComponent(ChunkComponentKind.Terrain, "region").ConfigureAwait(false);
        var poi = await ReadComponent(ChunkComponentKind.Poi, "poi").ConfigureAwait(false);
        Component[] components = [terrain, poi];
        var cells = new List<SpatialTransferCell>(selection.Count);
        foreach (var (chunk, replace) in selection.OrderBy(p => p.Key.Slot))
        {
            token.ThrowIfCancellationRequested();
            var source = terrain.SourceSlots.GetValueOrDefault(chunk.Slot);
            var target = terrain.TargetSlots.GetValueOrDefault(chunk.Slot);
            var sourcePoi = poi.SourceSlots.GetValueOrDefault(chunk.Slot);
            var targetPoi = poi.TargetSlots.GetValueOrDefault(chunk.Slot);
            var kind = source is null ? SpatialTransferCellKind.SourceAbsent
                : !Supported(source) || !Supported(target) || !Supported(sourcePoi) || !Supported(targetPoi) ? SpatialTransferCellKind.Locked
                : target is null ? SpatialTransferCellKind.Fill
                : Exact(source, target) && Exact(sourcePoi, targetPoi) ? SpatialTransferCellKind.Equal
                : (source.PayloadHash == target.PayloadHash || source.ContentIdentity is not null && source.ContentIdentity == target.ContentIdentity)
                    && sourcePoi?.PayloadHash == targetPoi?.PayloadHash
                    ? SpatialTransferCellKind.StorageOnly : SpatialTransferCellKind.Different;
            cells.Add(new(chunk.X, chunk.Z, kind, kind == SpatialTransferCellKind.Fill || replace && kind == SpatialTransferCellKind.Different));
        }
        static bool Exact(MergeChunk? a, MergeChunk? b) => a?.EncodedPayloadHash == b?.EncodedPayloadHash
            && a?.Compression == b?.Compression && a?.Timestamp == b?.Timestamp && a?.ExternalPath == b?.ExternalPath;
        var sourcePaths = Inventory(components.Select(c => c.Source));
        var targetPaths = Inventory(components.Select(c => c.Target));
        var writes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var component in components)
            foreach (var cell in cells.Where(c => c.UseSource))
            {
                var slot = new ChunkKey(cell.X, cell.Y).Slot;
                var from = component.SourceSlots.GetValueOrDefault(slot);
                var to = component.TargetSlots.GetValueOrDefault(slot);
                if (from is null && to is null) continue;
                writes.Add(component.Path);
                if (to?.ExternalPath is { } old) writes.Add(old);
                if (from?.ExternalPath is { } external)
                {
                    if (to?.ExternalPath != external && await Exists(request.Target.Files, external, token).ConfigureAwait(false))
                        throw new InvalidDataException("An unreferenced target external file occupies " + external);
                    writes.Add(external);
                }
            }
        var id = $"r.{key.X}.{key.Z}";
        // Include every original slot, including target slots outside the selection that the writer must preserve.
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new { request.OperationId, request.PolicyVersion, request.Source.World.Compatibility,
            Source = request.Source.Identity, Target = request.Target.Identity, id, cells, components = components.Select(c =>
                new { c.Path, Source = c.Source?.Chunks, Target = c.Target?.Chunks }) });
        var group = new SpatialTransferGroup(id, Convert.ToHexString(SHA256.HashData(evidence)), cells, sourcePaths, targetPaths, [.. writes]);
        return new(group, components);

        async Task<Component> ReadComponent(ChunkComponentKind kind, string directory)
        {
            var path = $"{prefix}{directory}/r.{key.X}.{key.Z}.mca";
            var address = new RegionAddress("", MinecraftPathGrammar.Overworld, key.X, key.Z, kind);
            return new(path, address, await ReadRegion(request.Source.Files, path, address, budget, token).ConfigureAwait(false),
                await ReadRegion(request.Target.Files, path, address, budget, token).ConfigureAwait(false));
        }
    }

    private static string[] Inventory(IEnumerable<MergeRegionIndex?> regions)
        => regions.OfType<MergeRegionIndex>().SelectMany(r => r.Chunks.Select(c => c.ExternalPath).OfType<string>().Prepend(r.Path))
            .Order(StringComparer.Ordinal).ToArray();

    private static async ValueTask<bool> Exists(IMergeSourceView view, string path, CancellationToken token)
    {
        var result = await view.InspectPathAsync(path, token).ConfigureAwait(false);
        return result.Presence switch
        {
            MergePathPresence.Absent => false,
            MergePathPresence.Present when result.Entry is not { IsDirectory: true } => true,
            _ => throw new InvalidDataException("Incomplete file coverage: " + path)
        };
    }

    private static async Task<MergeRegionIndex?> ReadRegion(IMergeSourceView view, string path, RegionAddress address, DecodeBudget budget, CancellationToken token)
    {
        if (!await Exists(view, path, token).ConfigureAwait(false)) return null;
        return await MergeRegion.ReadTransferAsync(path, address, async (name, ct) =>
        {
            var stream = await view.OpenReadAsync(name, ct).ConfigureAwait(false);
            try
            {
                var limit = name.EndsWith(".mcc", StringComparison.Ordinal) ? AnvilReader.MaximumChunkBytes : 1024L * 1024 * 1024;
                if (!stream.CanSeek || stream.Length > limit) throw new InvalidDataException("Transfer file exceeds its input budget: " + name);
                return stream;
            }
            catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
        }, budget.Charge, token).ConfigureAwait(false);
    }

    private static async Task<Prepared> Recheck(SpatialTransferRequest request, string policy, SpatialTransferGroup group, CancellationToken token)
    {
        var regions = SelectRegions(request, policy, token, out int version);
        foreach (var (key, selection) in regions)
        {
            if (group.Id != $"r.{key.X}.{key.Z}") continue;
            var current = await PrepareAsync(request, key, selection, version, token).ConfigureAwait(false);
            if (current.Plan.Evidence == group.Evidence && group.Cells.SequenceEqual(current.Plan.Cells)
                && group.OutputPaths.SequenceEqual(current.Plan.OutputPaths) && group.SourcePaths.SequenceEqual(current.Plan.SourcePaths)
                && group.TargetPaths.SequenceEqual(current.Plan.TargetPaths)) return current;
            break;
        }
        throw new InvalidDataException("Transfer plan no longer matches the inputs and choices.");
    }

    private static List<MergeChunkSource> Compose(Component c, HashSet<int> selected)
        => (c.Target?.Chunks ?? []).Where(chunk => !selected.Contains(chunk.Slot)).Select(chunk => new MergeChunkSource(c.Target!, chunk, 1))
            .Concat((c.Source?.Chunks ?? []).Where(chunk => selected.Contains(chunk.Slot)).Select(chunk => new MergeChunkSource(c.Source!, chunk, 0)))
            .OrderBy(s => s.Chunk.Slot).ToList();

    internal static async Task BuildAsync(SpatialTransferRequest request, string policy, SpatialTransferGroup group, ISpatialTransferOutput output,
        CancellationToken token)
    {
        var prepared = await Recheck(request, policy, group, token).ConfigureAwait(false);
        var selected = group.Cells.Where(c => c.UseSource).Select(c => new ChunkKey(c.X, c.Y).Slot).ToHashSet();
        foreach (var c in prepared.Components.Where(c => group.OutputPaths.Contains(c.Path, StringComparer.Ordinal)))
        {
            var chosen = Compose(c, selected);
            await using (var stream = await output.OpenWriteAsync(c.Path, token).ConfigureAwait(false))
                await MergeRegion.WriteAsync(chosen, stream, (side, path, ct) =>
                    (side == 0 ? request.Source : request.Target).Files.OpenReadAsync(path, ct), token).ConfigureAwait(false);
            foreach (var item in chosen.Where(s => s.Side == 0 && s.Chunk.ExternalPath is not null))
            {
                var path = item.Chunk.ExternalPath!;
                await using var input = await request.Source.Files.OpenReadAsync(path, token).ConfigureAwait(false);
                await using var destination = await output.OpenWriteAsync(path, token).ConfigureAwait(false);
                await input.CopyToAsync(destination, token).ConfigureAwait(false);
            }
            foreach (var old in c.TargetSlots.Values.Where(chunk => selected.Contains(chunk.Slot) && chunk.ExternalPath is not null
                         && c.SourceSlots.GetValueOrDefault(chunk.Slot)?.ExternalPath is null))
                await output.DeleteAsync(old.ExternalPath!, token).ConfigureAwait(false);
        }
    }

    internal static async Task VerifyAsync(SpatialTransferRequest request, string policy, SpatialTransferGroup group, IMergeSourceView output,
        CancellationToken token)
    {
        var prepared = await Recheck(request, policy, group, token).ConfigureAwait(false);
        var selected = group.Cells.Where(c => c.UseSource).Select(c => new ChunkKey(c.X, c.Y).Slot).ToHashSet();
        var outputBudget = new DecodeBudget();
        foreach (var c in prepared.Components.Where(c => group.OutputPaths.Contains(c.Path, StringComparer.Ordinal)))
        {
            // Reparse the published candidate's complete region and external payloads through the output accessor.
            var actual = await ReadRegion(output, c.Path, c.Address, outputBudget, token).ConfigureAwait(false);
            var expected = Compose(c, selected);
            if (actual is null || actual.Chunks.Count != expected.Count || !actual.Chunks.Select(Proof).SequenceEqual(expected.Select(v => Proof(v.Chunk))))
                throw new InvalidDataException("Transfer output failed slot verification: " + c.Path);
            foreach (var old in c.TargetSlots.Values.Where(chunk => selected.Contains(chunk.Slot) && chunk.ExternalPath is not null
                         && c.SourceSlots.GetValueOrDefault(chunk.Slot)?.ExternalPath is null))
                if (await Exists(output, old.ExternalPath!, token).ConfigureAwait(false))
                    throw new InvalidDataException("Obsolete output external file remains: " + old.ExternalPath);
        }
        static (int, uint, byte, string?, string, string?) Proof(MergeChunk c) =>
            (c.Slot, c.Timestamp, c.Compression, c.ExternalPath, c.PayloadHash, c.EncodedPayloadHash);
    }
}
