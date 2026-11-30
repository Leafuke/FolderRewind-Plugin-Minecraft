using fNbt;
using FolderRewind.Plugin.Abstractions;
using MineRewind.World;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin : IStandaloneSpatialTransferCapability
{
    internal const int TransferDataVersion = 3700;
    internal const string TransferLayout = "java/3700/minecraft:overworld/vanilla";
    public string PolicyVersion => "overworld-columns/2";

    public ValueTask<IReadOnlyList<SpatialTransferWorld>> InspectInputAsync(string selectedRoot, PluginInvocationContext context)
    {
        EnsureActivated();
        return new(Task.Run<IReadOnlyList<SpatialTransferWorld>>(() =>
        {
            var token = context.OperationCancellation;
            var observation = WorldObserver.Observe(selectedRoot, token);
            if (!observation.IsComplete) throw new InvalidDataException("Cannot identify the complete world layout.");
            return observation.Worlds.Where(w => w.HasPrimaryMetadata).Select(w =>
                InspectTransferWorld(w.Path, Path.GetRelativePath(selectedRoot, w.Path).Replace('\\', '/'), token)).ToArray();
        }, context.OperationCancellation));
    }

    private static SpatialTransferWorld InspectTransferWorld(string root, string relative, CancellationToken token)
    {
        var metadata = WorldMetadataReader.Read(root, root, token, _ => { });
        var layout = WorldLayoutReader.Read(root, root, true, token);
        var regionKeys = layout.Dimensions.Where(d => d.Id == MinecraftPathGrammar.Overworld)
            .SelectMany(d => d.RegionFiles).Where(f => f.Component == ChunkComponentKind.Terrain).Select(f => f.Region).ToArray();
        var bounds = regionKeys.Length == 0 ? new SpatialPreviewBounds(0, 0, 512, 512)
            : new(regionKeys.Min(r => r.X) * 512d, regionKeys.Min(r => r.Z) * 512d,
                (regionKeys.Max(r => r.X) + 1d) * 512, (regionKeys.Max(r => r.Z) + 1d) * 512);
        var modern = metadata.DataVersion == 4790;
        var family = modern ? WorldLayoutFamily.Namespaced : WorldLayoutFamily.Legacy;
        var compatible = metadata.DataVersion is TransferDataVersion or 4790 && layout.IsComplete && layout.Issues.Count == 0
            && regionKeys.Length != 0 && layout.Dimensions.All(d => d.Family == family
                && d.Id is MinecraftPathGrammar.Overworld or MinecraftPathGrammar.Nether or MinecraftPathGrammar.End);
        var compatibility = compatible ? ReadTransferEnvironment(root, modern, token) : "";
        return new(relative, metadata.Name, metadata.DataVersion switch { 3700 => "1.20.4 (3700)", 4790 => "26.1.2 (4790)", _ => $"{metadata.DataVersion}" },
            compatibility, MinecraftPathGrammar.Overworld, bounds, metadata.Seed, ["session.lock"]);
    }

    internal const string ModernLayout = "java/4790/minecraft:overworld/";
    internal static bool IsTransferLayout(string value) => value is TransferLayout or ModernLayout + "vanilla" or ModernLayout + "fabric-tags";

    private static string ReadTransferEnvironment(string root, bool modern, CancellationToken token)
    {
        using var file = File.OpenRead(WorldPaths.RequireContained(root, Path.Combine(root, "level.dat")));
        var data = BoundedNbtReader.Read(file, NbtReadLimits.Display, token, t => t.Name != "Player").RootTag["Data"] as NbtCompound;
        if (data is null) return "";
        NbtCompound? settings = data["WorldGenSettings"] as NbtCompound;
        string layout;
        if (modern)
        {
            if ((data["DataPacks"] as NbtCompound)?["Enabled"] is not NbtList enabled) return "";
            var packs = enabled.OfType<NbtString>().Select(p => p.Value).ToHashSet(StringComparer.Ordinal);
            if (packs.Count != enabled.Count) return "";
            layout = packs.SetEquals(["vanilla"]) ? ModernLayout + "vanilla"
                : packs.SetEquals(["vanilla", "fabric-convention-tags-v2"]) ? ModernLayout + "fabric-tags" : "";
            if (layout.Length == 0) return "";
            var path = Path.Combine(root, "data", "minecraft", "world_gen_settings.dat");
            if (!File.Exists(path)) return "";
            using var generation = File.OpenRead(WorldPaths.RequireContained(root, path));
            settings = BoundedNbtReader.Read(generation, NbtReadLimits.Display, token).RootTag["data"] as NbtCompound;
        }
        else
        {
            if (!IsComparableVanilla(ReadEnvironmentEvidence(root, data, TransferDataVersion, WorldLayoutFamily.Legacy, token))) return "";
            layout = TransferLayout;
        }
        var dimensions = settings?["dimensions"] as NbtCompound;
        var overworld = dimensions?[MinecraftPathGrammar.Overworld] as NbtCompound;
        return dimensions is not null && dimensions.All(d => d.Name is MinecraftPathGrammar.Overworld or MinecraftPathGrammar.Nether or MinecraftPathGrammar.End)
            && overworld?["type"] is NbtString { Value: MinecraftPathGrammar.Overworld }
            && (overworld["generator"] as NbtCompound)?["type"] is NbtString { Value: "minecraft:flat" or "minecraft:noise" } ? layout : "";
    }

    public ValueTask<StoppedSourceProtectionResult> AcquireInputAsync(string pinnedWorldRoot, SpatialTransferWorld expected, PluginInvocationContext context)
    {
        EnsureActivated();
        return new(Task.Run(() =>
        {
            var token = context.OperationCancellation;
            MinecraftStoppedWorldLock? held = null;
            try
            {
                held = OpenStoppedWorldLock(pinnedWorldRoot);
                var observed = WorldObserver.Observe(pinnedWorldRoot, token);
                if (!observed.IsComplete || observed.Worlds is not [{ HasPrimaryMetadata: true }])
                    return new StoppedSourceProtectionResult(Unknown(UnsupportedLayout), null);
                var actual = InspectTransferWorld(pinnedWorldRoot, ".", token);
                if (!IsTransferLayout(actual.Compatibility) || expected.Compatibility != actual.Compatibility
                    || actual.Seed != expected.Seed || actual.DisplayName != expected.DisplayName || actual.Version != expected.Version)
                    return new StoppedSourceProtectionResult(Unknown(MismatchedEnvironment), null);
                token.ThrowIfCancellationRequested();
                held.RequireHeld();
                var check = new StoppedSourceProtectionCheck(StoppedSourceState.Stopped, []);
                var lease = new StoppedWorldLease(pinnedWorldRoot, held, check);
                held = null;
                return new StoppedSourceProtectionResult(check, lease);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            { return new StoppedSourceProtectionResult(new(StoppedSourceState.InUse, []), null); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NbtFormatException)
            { return new StoppedSourceProtectionResult(LockUnknown(pinnedWorldRoot, error), null); }
            finally { held?.Dispose(); }
        }, context.OperationCancellation));
    }

    public ValueTask<SpatialTransferPlan> PlanAsync(SpatialTransferRequest request, PluginInvocationContext context)
    {
        EnsureActivated();
        return new(MinecraftTerrainTransfer.PlanAsync(request, PolicyVersion, context.OperationCancellation));
    }

    public ValueTask BuildGroupAsync(SpatialTransferRequest request, SpatialTransferGroup group, ISpatialTransferOutput output, PluginInvocationContext context)
    {
        EnsureActivated();
        return new(MinecraftTerrainTransfer.BuildAsync(request, PolicyVersion, group, output, context.OperationCancellation));
    }

    public ValueTask VerifyGroupAsync(SpatialTransferRequest request, SpatialTransferGroup group, IMergeSourceView output, PluginInvocationContext context)
    {
        EnsureActivated();
        return new(MinecraftTerrainTransfer.VerifyAsync(request, PolicyVersion, group, output, context.OperationCancellation));
    }
}
