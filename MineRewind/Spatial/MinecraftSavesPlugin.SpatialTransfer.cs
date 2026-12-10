using System.Globalization;
using fNbt;
using FolderRewind.Plugin.Abstractions;
using MineRewind.World;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin : IStandaloneSpatialTransferCapability
{
    public string PolicyVersion => "overworld-columns/3";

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
        var metadata = WorldMetadataReader.Read(root, root, NbtReadLimits.Display, _ => { }, token);
        var layout = WorldLayoutReader.Read(root, root, true, token);
        var overworlds = layout.Dimensions.Where(d => d.Id == MinecraftPathGrammar.Overworld).ToArray();
        var regionKeys = overworlds
            .SelectMany(d => d.RegionFiles).Where(f => f.Component == ChunkComponentKind.Terrain).Select(f => f.Region).ToArray();
        var bounds = regionKeys.Length == 0 ? new SpatialPreviewBounds(0, 0, 512, 512)
            : new(regionKeys.Min(r => r.X) * 512d, regionKeys.Min(r => r.Z) * 512d,
                (regionKeys.Max(r => r.X) + 1d) * 512, (regionKeys.Max(r => r.Z) + 1d) * 512);
        var compatibility = metadata.DataVersion is { } version && SurfaceReader.SupportsVersion(version)
            && layout.IsComplete && layout.Issues.Count == 0 && regionKeys.Length != 0
            && overworlds is [{ Family: var family }] && family == WorldLayoutReader.BuiltInFamily(version)
            ? TransferCompatibility(version) : "";
        var displayVersion = metadata.DataVersion?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (displayVersion.Length != 0 && !string.IsNullOrWhiteSpace(metadata.VersionName))
            displayVersion = $"{metadata.VersionName} ({displayVersion})";
        return new(relative, metadata.Name, displayVersion, compatibility, MinecraftPathGrammar.Overworld, bounds, metadata.Seed, ["session.lock"]);
    }

    private static string TransferCompatibility(int version)
    {
        var family = WorldLayoutReader.BuiltInFamily(version) == WorldLayoutFamily.Namespaced ? "namespaced" : "legacy";
        return FormattableString.Invariant($"java/{version}/{MinecraftPathGrammar.Overworld}/{family}");
    }

    internal static bool TryGetTransferVersion(string compatibility, out int version)
    {
        version = 0;
        var parts = compatibility.Split('/', 4);
        return parts.Length == 4 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && SurfaceReader.SupportsVersion(version) && compatibility == TransferCompatibility(version);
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
                if (actual.Compatibility.Length == 0 || expected.Compatibility != actual.Compatibility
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
