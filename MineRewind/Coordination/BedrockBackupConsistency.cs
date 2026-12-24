using FolderRewind.Plugin.Abstractions;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin
{
    private sealed class BedrockBackupConsistency : IBackupConsistencyCapability
    {
        public ConfigKindRef Kind => BedrockKind;
        public bool SupportsCoordinationOnly => true;

        public ValueTask<IConsistencyLease> AcquireAsync(BackupConsistencyRequest request, PluginInvocationContext context)
        {
            context.OperationCancellation.ThrowIfCancellationRequested();
            if (!request.CoordinationOnly || request.Config.Kind != Kind)
                throw new NotSupportedException("Bedrock requires Host-owned source capture.");

            var root = Path.GetFullPath(request.Folder.Path);
            var probe = MinecraftWorldLockProbe.InspectBedrock(root);
            if (probe.State == WorldLockState.Released)
                return ValueTask.FromResult<IConsistencyLease>(new MinecraftConsistencyLease(root, []));

            var code = probe.State == WorldLockState.InUse
                ? "minerewind.consistency_raw_source" : "minerewind.world_identity_unresolved";
            if (request.Intent == ConsistencyIntent.Require)
                throw new IOException(code, probe.Error);

            return ValueTask.FromResult<IConsistencyLease>(new MinecraftConsistencyLease(root,
                [Diagnostic(code, DiagnosticSeverity.Warning, "BackupConsistency", ("folderId", request.Folder.FolderId.ToString("D")))]));
        }
    }
}
