using System.Buffers.Binary;
using System.IO.Compression;
using fNbt;
using FolderRewind.Plugin.Abstractions;

namespace MineRewind.Tests;

public sealed partial class SemanticMergeTests
{
    [TestMethod]
    public async Task StandaloneColumnsKeepTargetByDefaultAndVerifyActualTerrainPoiAndExternalBytes()
    {
        const string region = "region/r.0.0.mca", poi = "poi/r.0.0.mca", external = "region/c.0.0.mcc";
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var externalRegion = ExternalRegion();
        externalRegion[8196] = 129; // gzip, external flag
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(Column(0, 7));
        var source = World((region, externalRegion), (external, compressed.ToArray()), (poi, Region((0, Poi(4)))));
        var target = World((region, Region((0, Column(0, 2)), (1, Column(1, 5)))), (poi, Region((0, Poi(1)), (1, Poi(2)))),
            ("entities/r.0.0.mca", [6, 7]), ("playerdata/user.dat", [9]));
        var request = Request(provider, source, target, new(-1, 0, 16, 16), false);
        var plan = await provider.PlanAsync(request, context);
        Assert.HasCount(2, plan.Groups);
        Assert.IsTrue(plan.Groups.SelectMany(g => g.Cells).All(c => !c.UseSource));
        request = request with { Selections = [new(new(-1, 0, 16, 16), true)] };
        var group = (await provider.PlanAsync(request, context)).Groups.Single(g => g.Cells.Any(c => c.UseSource));
        var result = target.ToDictionary();
        await provider.BuildGroupAsync(request, group, new TransferOutput(result), context);
        var view = new TransferView(result);
        await provider.VerifyGroupAsync(request, group, view, context);
        CollectionAssert.AreEqual(source[external], result[external]);
        CollectionAssert.AreEqual(target["entities/r.0.0.mca"], result["entities/r.0.0.mca"]);
        CollectionAssert.AreEqual(target["playerdata/user.dat"], result["playerdata/user.dat"]);
        CollectionAssert.AreEqual(Poi(4), Slot(result[poi], 0));
        CollectionAssert.AreEqual(Poi(2), Slot(result[poi], 1));
        CollectionAssert.AreEqual(Column(1, 5), Slot(result[region], 1));
        CollectionAssert.AreEqual(Column(0, 2), Slot(target[region], 0));
        // Gzip MTIME is outside the decompressed payload. Its modification must still invalidate the output.
        result[external] = (byte[])source[external].Clone();
        result[external][4] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.VerifyGroupAsync(request, group, view, context));
        result.Remove(external);
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await provider.VerifyGroupAsync(request, group, view, context));
        result[external] = source[external];
        result[region] = Region((0, Column(0, 7)), (1, Column(1, 8)));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.VerifyGroupAsync(request, group, view, context));
    }

    [TestMethod]
    public async Task StandaloneColumnsFillClearOwnedPoiAndLockUnprovedOrEmbeddedSlots()
    {
        const string region = "region/r.0.0.mca", poi = "poi/r.0.0.mca";
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var source = World((region, Region((0, Column(0, 1)), (1, Column(1, 2, embedded: true)), (2, Column(2, 3, version: 3465)))));
        var target = World((poi, ExternalRegion()), ("poi/c.0.0.mcc", Poi(3)));
        var request = Request(provider, source, target, new(0, 0, 48, 16), false);
        var group = (await provider.PlanAsync(request, context)).Groups.Single();
        CollectionAssert.AreEqual(new[] { SpatialTransferCellKind.Fill, SpatialTransferCellKind.Locked, SpatialTransferCellKind.Locked },
            group.Cells.Select(c => c.Kind).ToArray());
        var result = target.ToDictionary();
        await provider.BuildGroupAsync(request, group, new TransferOutput(result), context);
        await provider.VerifyGroupAsync(request, group, new TransferView(result), context);
        Assert.IsFalse(result.ContainsKey("poi/c.0.0.mcc"));
        Assert.IsTrue(result[poi].All(b => b == 0));
        var invalid = request with { Source = request.Source with { Files = new TransferView(source, unknown: poi) } };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.PlanAsync(invalid, context));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.PlanAsync(request with { MaximumCells = 2 }, context));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await provider.PlanAsync(request, context with { OperationCancellation = new(true) }));
        source[region] = Region((0, Column(0, 9)));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.BuildGroupAsync(request, group, new TransferOutput(result), context));
    }

    [TestMethod]
    public async Task NamespacedOverworldKeepsRuntimeDifferencesAndWritesOnlySelectedTerrainAndPoi()
    {
        const string root = "dimensions/minecraft/overworld/";
        const string region = root + "region/r.0.0.mca", poi = root + "poi/r.0.0.mca";
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var first = Column(0, 1, version: 4790);
        var other = new NbtFile();
        using var stream = new MemoryStream(first);
        other.LoadFromStream(stream, NbtCompression.None);
        other.RootTag.Add(new NbtLong("LastUpdate", 123));
        var modded = new NbtFile();
        using var modStream = new MemoryStream(Column(3, 1, version: 4790));
        modded.LoadFromStream(modStream, NbtCompression.None);
        ((NbtCompound)((NbtList)modded.RootTag["block_entities"]!)[0]).Add(new NbtString("id", "example:machine"));
        var source = World((region, Region((0, first), (1, Column(1, 2, version: 4790)), (2, Column(2, 2, version: 4790)),
            (3, modded.SaveToBuffer(NbtCompression.None)))),
            (poi, Region((1, Poi(7, 4790)))));
        var target = World((region, Region((0, other.SaveToBuffer(NbtCompression.None)), (1, Column(1, 2, version: 4790)))),
            (poi, Region((1, Poi(6, 4790)))), ("region/r.0.0.mca", [1, 2]));
        var request = Request(provider, source, target, new(0, 0, 64, 16), true);
        var world = request.Source.World with { Compatibility = MinecraftSavesPlugin.ModernLayout + "fabric-tags", Version = "26.1.2 (4790)" };
        request = request with { Source = request.Source with { World = world }, Target = request.Target with { World = world } };
        var group = (await provider.PlanAsync(request, context)).Groups.Single();
        CollectionAssert.AreEqual(new[] { SpatialTransferCellKind.StorageOnly, SpatialTransferCellKind.Different, SpatialTransferCellKind.Fill, SpatialTransferCellKind.Locked },
            group.Cells.Select(c => c.Kind).ToArray());
        Assert.IsFalse(group.Cells[0].UseSource);
        var output = target.ToDictionary();
        await provider.BuildGroupAsync(request, group, new TransferOutput(output), context);
        await provider.VerifyGroupAsync(request, group, new TransferView(output), context);
        CollectionAssert.AreEqual(Slot(target[region], 0), Slot(output[region], 0));
        CollectionAssert.AreEqual(Poi(7, 4790), Slot(output[poi], 1));
        CollectionAssert.AreEqual(target["region/r.0.0.mca"], output["region/r.0.0.mca"]);
    }

    private static byte[] Slot(byte[] bytes, int slot)
    {
        var offset = (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(slot * 4)) >> 8) * 4096;
        var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
        return bytes.AsSpan(offset + 5, length - 1).ToArray();
    }
    private static byte[] Column(int x, int value, bool embedded = false, int version = 3700)
    {
        var root = new NbtCompound("") { new NbtInt("DataVersion", version), new NbtInt("xPos", x), new NbtInt("zPos", 0),
            new NbtString("Status", "minecraft:full"), new NbtList("sections", NbtTagType.Compound),
            new NbtList("block_entities", [new NbtCompound { new NbtInt("value", value) }]) };
        if (embedded) root.Add(new NbtList("entities", [new NbtCompound()]));
        return new NbtFile(root).SaveToBuffer(NbtCompression.None);
    }
    private static byte[] Poi(int marker, int version = 3700) => new NbtFile(new NbtCompound("") { new NbtInt("DataVersion", version),
        new NbtCompound("Sections"), new NbtInt("marker", marker) }).SaveToBuffer(NbtCompression.None);

    private static SpatialTransferRequest Request(MinecraftSavesPlugin provider, Dictionary<string, byte[]> source, Dictionary<string, byte[]> target,
        SpatialPreviewBounds bounds, bool replace)
    {
        var world = new SpatialTransferWorld(".", "World", "1.20.4 (3700)", MinecraftSavesPlugin.TransferLayout, "minecraft:overworld", bounds, "1", ["session.lock"]);
        return new(Guid.NewGuid(), provider.PolicyVersion, new("source", world, new TransferView(source)), new("target", world, new TransferView(target)),
            [new(bounds, replace)]);
    }
    private sealed class TransferView(Dictionary<string, byte[]> files, string? unknown = null) : IMergeSourceView
    {
        public ValueTask<MergePathCoverage> InspectPathAsync(string path, CancellationToken token)
            => ValueTask.FromResult(new MergePathCoverage(path, path == unknown ? MergePathPresence.Unknown :
                files.ContainsKey(path) ? MergePathPresence.Present : MergePathPresence.Absent, null, []));
        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token)
            => ValueTask.FromResult<Stream>(new MemoryStream(files.TryGetValue(path, out var bytes) ? bytes : throw new FileNotFoundException(path), false));
        public ValueTask<MergeInputPage> ReadPageAsync(string? cursor, int count, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class TransferOutput(Dictionary<string, byte[]> files) : ISpatialTransferOutput
    {
        public ValueTask<Stream> OpenWriteAsync(string path, CancellationToken token) => ValueTask.FromResult<Stream>(new Capture(bytes => files[path] = bytes));
        public ValueTask DeleteAsync(string path, CancellationToken token) { files.Remove(path); return ValueTask.CompletedTask; }
    }
}

public sealed partial class V3VerticalSliceTests
{
    [TestMethod]
    public async Task StandaloneInspectionAndGuardRequireTheObservedOfflineVanillaWorld()
    {
        using var world = CreateStoppedWorld(3700);
        var root = world.WorldPath;
        var path = Path.Combine(root, "level.dat");
        var level = new NbtFile(path);
        var data = (NbtCompound)level.RootTag["Data"]!;
        data.Add(new NbtCompound("WorldGenSettings") { new NbtLong("seed", 123), new NbtCompound("dimensions")
            { new NbtCompound("minecraft:overworld") { new NbtString("type", "minecraft:overworld"),
                new NbtCompound("generator") { new NbtString("type", "minecraft:flat") } } } });
        level.SaveToFile(path, NbtCompression.GZip);
        var fixture = Activate();
        var cap = (IStandaloneSpatialTransferCapability)fixture.Plugin;
        var description = (await cap.InspectInputAsync(root, fixture.Invocation)).Single();
        Assert.IsFalse(string.IsNullOrEmpty(description.Compatibility));
        var check = await cap.AcquireInputAsync(root, description, fixture.Invocation);
        Assert.AreEqual(StoppedSourceState.Stopped, check.Check.State);
        await using (var guard = check.Lease!)
        {
            Assert.Throws<IOException>(() => AttemptGameOpen(Path.Combine(root, "session.lock")));
            Assert.AreEqual(StoppedSourceState.Stopped, (await guard.RevalidateAsync(default)).State);
        }
        File.Delete(Path.Combine(root, "session.lock"));
        Assert.IsNull((await cap.AcquireInputAsync(root, description, fixture.Invocation)).Lease);
        Assert.IsFalse(File.Exists(Path.Combine(root, "session.lock")));
        ((NbtByte)data["WasModded"]!).Value = 1;
        level.SaveToFile(path, NbtCompression.GZip);
        Assert.AreEqual("", (await cap.InspectInputAsync(root, fixture.Invocation)).Single().Compatibility);
    }
}
