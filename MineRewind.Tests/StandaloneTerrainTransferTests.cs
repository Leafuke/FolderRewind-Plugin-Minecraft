using System.Buffers.Binary;
using System.IO.Compression;
using fNbt;
using FolderRewind.Plugin.Abstractions;
using MineRewind.World;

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
    [DataRow(4790)]
    [DataRow(5023)]
    public async Task NamespacedOverworldKeepsRuntimeDifferencesAndTransfersCustomTerrainAndPoi(int version)
    {
        const string root = "dimensions/minecraft/overworld/";
        const string region = root + "region/r.0.0.mca", poi = root + "poi/r.0.0.mca";
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var first = Column(0, 1, version: version);
        var other = new NbtFile();
        using var stream = new MemoryStream(first);
        other.LoadFromStream(stream, NbtCompression.None);
        other.RootTag.Add(new NbtLong("LastUpdate", 123));
        var modded = new NbtFile();
        using var modStream = new MemoryStream(Column(3, 1, version: version));
        modded.LoadFromStream(modStream, NbtCompression.None);
        ((NbtCompound)((NbtList)modded.RootTag["block_entities"]!)[0]).Add(new NbtString("id", "example:machine"));
        NbtTag customBlock = version == 5023 ? new NbtString(null, "example:ore") : new NbtCompound { new NbtString("Name", "example:ore") };
        ((NbtList)modded.RootTag["sections"]!).Add(new NbtCompound
        {
            new NbtByte("Y", 0), new NbtCompound("block_states") { new NbtList("palette", [customBlock]) },
            new NbtCompound("biomes") { new NbtList("palette", [new NbtString(null, "example:biome")]) }
        });
        var moddedTerrain = modded.SaveToBuffer(NbtCompression.None);
        var station = new NbtCompound { new NbtString("type", "example:station"), new NbtIntArray("pos", [48, 64, 0]) };
        var moddedPoi = new NbtFile(new NbtCompound("")
        {
            new NbtInt("DataVersion", version),
            new NbtCompound("Sections") { new NbtCompound("4") { new NbtList("Records", [station]) } }
        }).SaveToBuffer(NbtCompression.None);
        var source = World((region, Region((0, first), (1, Column(1, 2, version: version)), (2, Column(2, 2, version: version)), (3, moddedTerrain))),
            (poi, Region((1, Poi(7, version)), (3, moddedPoi))));
        var target = World((region, Region((0, other.SaveToBuffer(NbtCompression.None)), (1, Column(1, 2, version: version)))),
            (poi, Region((1, Poi(6, version)))), ("region/r.0.0.mca", [1, 2]));
        var request = Request(provider, source, target, new(0, 0, 64, 16), true, $"java/{version}/minecraft:overworld/namespaced");
        var group = (await provider.PlanAsync(request, context)).Groups.Single();
        CollectionAssert.AreEqual(new[] { SpatialTransferCellKind.StorageOnly, SpatialTransferCellKind.Different, SpatialTransferCellKind.Fill, SpatialTransferCellKind.Fill },
            group.Cells.Select(c => c.Kind).ToArray());
        Assert.IsFalse(group.Cells[0].UseSource);
        var output = target.ToDictionary();
        await provider.BuildGroupAsync(request, group, new TransferOutput(output), context);
        await provider.VerifyGroupAsync(request, group, new TransferView(output), context);
        CollectionAssert.AreEqual(Slot(target[region], 0), Slot(output[region], 0));
        CollectionAssert.AreEqual(Poi(7, version), Slot(output[poi], 1));
        CollectionAssert.AreEqual(moddedTerrain, Slot(output[region], 3));
        CollectionAssert.AreEqual(moddedPoi, Slot(output[poi], 3));
        CollectionAssert.AreEqual(target["region/r.0.0.mca"], output["region/r.0.0.mca"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StandaloneTransferKeepsLz4StorageAndValidatesTheOutputChecksum(bool external)
    {
        const string region = "region/r.0.0.mca", externalPath = "region/c.0.0.mcc";
        const int version = 4671;
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var payload = WorldReadTests.Lz4BlockPayload(Column(0, 7, version: version), compressed: external);
        var sourceRegion = external ? ExternalRegion() : Region((0, payload));
        sourceRegion[8196] = external ? (byte)132 : (byte)4;
        var source = World((region, sourceRegion));
        if (external) source.Add(externalPath, payload);
        var previous = Column(0, 2, version: version);
        var outsideSelection = Column(1, 5, version: version);
        var target = World((region, Region((0, previous), (1, outsideSelection))));
        var request = Request(provider, source, target, new(0, 0, 16, 16), true, "java/4671/minecraft:overworld/legacy");
        var group = (await provider.PlanAsync(request, context)).Groups.Single();
        Assert.IsTrue(group.Cells.Single().UseSource);
        var output = target.ToDictionary();
        await provider.BuildGroupAsync(request, group, new TransferOutput(output), context);
        await provider.VerifyGroupAsync(request, group, new TransferView(output), context);
        Assert.AreEqual(sourceRegion[8196], output[region][8196]);
        CollectionAssert.AreEqual(payload, external ? output[externalPath] : Slot(output[region], 0));
        CollectionAssert.AreEqual(previous, Slot(target[region], 0));
        CollectionAssert.AreEqual(outsideSelection, Slot(output[region], 1));
        var corruptedFile = external ? externalPath : region;
        output[corruptedFile] = (byte[])output[corruptedFile].Clone();
        output[corruptedFile][(external ? 0 : 8197) + 17] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.VerifyGroupAsync(request, group, new TransferView(output), context));
    }

    [TestMethod]
    public async Task StandalonePlanningRejectsDifferentDataVersionsInTheSameLayout()
    {
        var provider = new MinecraftSavesPlugin();
        await provider.ActivateAsync(new Activation(), default);
        var context = new PluginInvocationContext(new(MinecraftSavesPlugin.PluginIdentity), null!, default, default);
        var request = Request(provider, World(), World(), new(0, 0, 16, 16), true);
        request = request with { Target = request.Target with
            { World = request.Target.World with { Compatibility = "java/3837/minecraft:overworld/legacy" } } };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await provider.PlanAsync(request, context));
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
        SpatialPreviewBounds bounds, bool replace, string compatibility = "java/3700/minecraft:overworld/legacy")
    {
        var world = new SpatialTransferWorld(".", "World", "", compatibility, "minecraft:overworld", bounds, "1", ["session.lock"]);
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
    public static IEnumerable<object[]> PreviewTransferVersions => SurfaceReader.SupportedVersions.Order().Select(version => new object[] { version });

    [TestMethod]
    [DynamicData(nameof(PreviewTransferVersions))]
    public async Task StandaloneInspectionAcceptsEachPreviewVersion(int version)
    {
        using var world = CreateStoppedWorld(version);
        var fixture = Activate();
        var cap = (IStandaloneSpatialTransferCapability)fixture.Plugin;
        var description = (await cap.InspectInputAsync(world.WorldPath, fixture.Invocation)).Single();
        Assert.IsTrue(MinecraftSavesPlugin.TryGetTransferVersion(description.Compatibility, out var transferVersion));
        Assert.AreEqual(version, transferVersion);
    }

    [TestMethod]
    public async Task StandaloneInspectionRejectsUnknownVersionsAndAmbiguousOverworlds()
    {
        using var unsupported = CreateStoppedWorld(2859);
        using var ambiguous = CreateStoppedWorld(4786);
        var legacy = Path.Combine(ambiguous.WorldPath, "region");
        Directory.CreateDirectory(legacy);
        File.WriteAllBytes(Path.Combine(legacy, "r.0.0.mca"), new byte[8192]);
        var fixture = Activate();
        var cap = (IStandaloneSpatialTransferCapability)fixture.Plugin;
        Assert.AreEqual("", (await cap.InspectInputAsync(unsupported.WorldPath, fixture.Invocation)).Single().Compatibility);
        Assert.AreEqual("", (await cap.InspectInputAsync(ambiguous.WorldPath, fixture.Invocation)).Single().Compatibility);
    }

    [TestMethod]
    public async Task StandaloneInspectionAndGuardAllowWorldsWithDifferentConfigurations()
    {
        using var source = CreateStoppedWorld(5023);
        using var target = CreateStoppedWorld(5023);
        var root = source.WorldPath;
        var path = Path.Combine(root, "level.dat");
        var level = new NbtFile(path);
        var data = (NbtCompound)level.RootTag["Data"]!;
        ((NbtByte)data["WasModded"]!).Value = 1;
        ((NbtList)data["ServerBrands"]!).Add(new NbtString(null, "fabric"));
        ((NbtList)((NbtCompound)data["DataPacks"]!)["Enabled"]!).Add(new NbtString(null, "file/custom"));
        data.Add(new NbtCompound("Version") { new NbtString("Name", "26.3") });
        level.SaveToFile(path, NbtCompression.GZip);
        var custom = Path.Combine(root, "dimensions", "example", "moon", "region");
        Directory.CreateDirectory(custom);
        File.WriteAllBytes(Path.Combine(custom, "r.0.0.mca"), new byte[8192]);
        var fixture = Activate();
        var cap = (IStandaloneSpatialTransferCapability)fixture.Plugin;
        var description = (await cap.InspectInputAsync(Path.GetDirectoryName(root)!, fixture.Invocation)).Single();
        var targetDescription = (await cap.InspectInputAsync(Path.GetDirectoryName(target.WorldPath)!, fixture.Invocation)).Single();
        Assert.IsFalse(string.IsNullOrEmpty(description.Compatibility));
        Assert.AreEqual(description.Compatibility, targetDescription.Compatibility);
        Assert.AreEqual("26.3 (5023)", description.Version);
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
    }
}
