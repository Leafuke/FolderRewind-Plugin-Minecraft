using FolderRewind.Plugin.Abstractions;
using MineRewind.Discovery;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin
{
    private sealed class SiblingWorlds(ConfigKindRef kind) : IConfigReconciliationCapability
    {
        public ConfigKindRef Kind => kind;

        public ValueTask<ConfigChangeProposal?> ProposeAsync(ConfigReconciliationRequest request, PluginInvocationContext context)
        {
            if (request.Config.Kind != Kind) throw new ArgumentException(nameof(request));
            var token = context.OperationCancellation;
            var paths = request.Config.Folders.Select(f => MinecraftDiscoveryContext.Normalize(f.Path))
                .Where(p => p is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var collectionName = Kind == BedrockKind ? "minecraftWorlds" : "saves";
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (path is null || !File.Exists(Path.Combine(path, "level.dat"))) continue;
                var parent = Path.GetDirectoryName(path);
                if (parent is not null && collectionName.Equals(Path.GetFileName(parent), StringComparison.OrdinalIgnoreCase)
                    && !paths.Contains(parent)) roots.Add(parent);
            }
            if (request.Config.ProviderStates.TryGetValue(MineRewindStateOwnerId, out var state)
                && state.Data.ValueKind == System.Text.Json.JsonValueKind.Object
                && state.Data.TryGetProperty("collectionRoot", out var stored) && stored.ValueKind == System.Text.Json.JsonValueKind.String
                && MinecraftDiscoveryContext.Normalize(stored.GetString() ?? "") is { } collection
                && Path.GetFileName(collection).Equals(collectionName, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(collection)) roots.Add(collection);
            roots.RemoveWhere(root => paths.Any(path => path is not null && IsWithin(path, root)));
            if (roots.Count == 0) return ValueTask.FromResult<ConfigChangeProposal?>(null);
            var edition = Kind == BedrockKind ? MinecraftEdition.Bedrock : MinecraftEdition.Java;
            var scan = MinecraftDiscoveryService.ScanCollections(roots, edition, token);
            var changes = scan.Instances.Where(i => (i.Edition == MinecraftEdition.Java) == (Kind == MinecraftKind))
                .SelectMany(i => i.Worlds).Where(w => roots.Contains(Path.GetDirectoryName(w.Path)!) && paths.Add(w.Path))
                .Select(w => (ConfigChange)new AddFolderChange(new(w.Path, w.Name, EmptyDraftStates))).ToArray();
            return ValueTask.FromResult<ConfigChangeProposal?>(new(Guid.NewGuid().ToString("N"), request.Config.ConfigId,
                request.Config.Revision, request.Reason, changes, scan.Diagnostics));
        }

        private static bool IsWithin(string ancestor, string path)
        {
            var relative = Path.GetRelativePath(ancestor, path);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    public IReadOnlyList<string> ExcludedRuntimeFiles => ["session.lock"];

    public async ValueTask<FolderMetadataResult> InspectFolderAsync(string worldRoot, PluginInvocationContext context)
    {
        var info = await MinecraftMetadataService.ReadWorldAsync(worldRoot, context.OperationCancellation);
        if (info.Fields.Count == 0) return info;
        try
        {
            var world = InspectTransferWorld(worldRoot, ".", context.OperationCancellation);
            if (world.Compatibility.Length != 0) return info;
            return info with { Diagnostics = [.. info.Diagnostics, Diagnostic("minerewind.preview.transfer_layout",
                DiagnosticSeverity.Information, "SpatialPreview", ("en-US", "Terrain transfer does not support this data version, dimension layout or generator."),
                ("zh-CN", "地形合并暂不支持此数据版本、维度布局或生成配置。"))] };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or fNbt.NbtFormatException)
        {
            return info with { Diagnostics = [.. info.Diagnostics, Diagnostic("minerewind.preview.transfer_unreadable", DiagnosticSeverity.Warning,
                "SpatialPreview", ("en-US", "Unable to read the environment for terrain transfer."), ("zh-CN", "无法读取地形合并所需的世界环境信息。"))] };
        }
    }

    public ValueTask<StoppedSourceProtectionResult> ProtectComparisonInputAsync(string worldRoot, PluginInvocationContext context)
    {
        context.OperationCancellation.ThrowIfCancellationRequested();
        var stopped = new StoppedSourceProtectionCheck(StoppedSourceState.Stopped, []);
        try
        {
            var guard = OpenStoppedWorldLock(worldRoot);
            return ValueTask.FromResult(new StoppedSourceProtectionResult(stopped, new StoppedWorldLease(worldRoot, guard, stopped)));
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 2)
        {
            // Downloaded worlds may never have been opened on this machine. The Host also
            // re-inventories and hashes both live trees before accepting either captured tree.
            return ValueTask.FromResult(new StoppedSourceProtectionResult(stopped, new MissingSessionMarker(worldRoot)));
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return ValueTask.FromResult(new StoppedSourceProtectionResult(new(StoppedSourceState.InUse, []), null));
        }
    }

    private sealed class MissingSessionMarker(string worldRoot) : IStoppedSourceProtectionLease
    {
        public ValueTask<StoppedSourceProtectionCheck> RevalidateAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var markerPresent = Directory.EnumerateFileSystemEntries(worldRoot, "session.lock").Any();
            return ValueTask.FromResult(new StoppedSourceProtectionCheck(markerPresent ? StoppedSourceState.Unknown : StoppedSourceState.Stopped, []));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
