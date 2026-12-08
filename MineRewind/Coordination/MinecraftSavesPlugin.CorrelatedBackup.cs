using FolderRewind.Plugin.Abstractions;
using MineRewind.World;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin
{
    private sealed class CorrelatedBackupRun(
        MinecraftSavesPlugin owner, BackupRunCoordinationRequest run, ICorrelatedOperationSteps? steps, bool folderCopy)
        : IBackupRunCoordinationSession, IAsyncSourceReadCompletion
    {
        private static readonly TimeSpan LiveReadWindow = TimeSpan.FromSeconds(150);
        private sealed record Freeze(string World, Guid StepId, long Started, CancellationTokenSource Deadline);
        private readonly SemaphoreSlim _gate = new(1);
        private readonly Dictionary<Guid, Freeze> _freezes = [];
        private readonly Dictionary<Guid, CopyWorldReadGuard> _copyGuards = [];
        private readonly Dictionary<Guid, PluginDiagnostic> _uncoordinatedCopies = [];
        private readonly Dictionary<Guid, string> _sealFailures = [];
        private readonly HashSet<Guid> _sealed = [];
        private readonly List<PluginDiagnostic> _diagnostics = [];
        private bool _closed;
        public bool RequiresExclusiveKnotLinkSession => false;
        public CancellationToken CaptureCancellation => CancellationToken.None;
        public IReadOnlyList<PluginDiagnostic> Diagnostics { get { lock (_diagnostics) return _diagnostics.ToArray(); } }

        public async ValueTask<IConsistencyLease> AcquireSourceAsync(BackupConsistencyRequest request, PluginInvocationContext context)
        {
            var folder = request.Folder;
            var source = run.Sources.SingleOrDefault(s => s.Folder.FolderId == folder.FolderId);
            if (!request.CoordinationOnly || run.Config.ConfigId != request.Config.ConfigId || request.Intent != run.Intent
                || source is null || !StringComparer.Ordinal.Equals(Path.GetFullPath(folder.Path), Path.GetFullPath(source.Folder.Path)))
                throw new InvalidOperationException("Source is outside the correlated run.");
            await _gate.WaitAsync(context.OperationCancellation).ConfigureAwait(false);
            CopyWorldReadGuard? pending = null;
            try
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_sealed.Contains(folder.FolderId))
                    throw new InvalidOperationException("This Source already completed its live read.");
                if (_copyGuards.TryGetValue(folder.FolderId, out var existing))
                {
                    existing.Validate(context.OperationCancellation);
                    var freeze = _freezes.GetValueOrDefault(folder.FolderId);
                    if (freeze?.Deadline.IsCancellationRequested == true) return Uncoordinated("minerewind.coordination_window_expired");
                    return _uncoordinatedCopies.TryGetValue(folder.FolderId, out var warning)
                        ? Lease(diagnostics: [warning]) : Lease(freeze);
                }
                var observed = BackupRunSession.Observe(source, context.OperationCancellation);
                if (observed.Issues.Any(i => i.Code == "primary_metadata_missing"))
                    AddDiagnostic(folder.FolderId, "minerewind.primary_metadata_missing", DiagnosticSeverity.Warning);
                var states = observed.Worlds.Select(w => (World: w, State: owner.ProbeWorldLock(w.Path).State)).ToArray();
                if (!observed.IsComplete || states.Any(s => s.State == WorldLockState.Unknown))
                    return Uncoordinated("minerewind.world_identity_unresolved");
                var active = states.Where(s => s.State == WorldLockState.InUse).ToArray();
                if (folderCopy)
                {
                    if (active.Length > 1) return Uncoordinated("minerewind.consistency_multiple_active_worlds");
                    try
                    {
                        pending = new CopyWorldReadGuard(owner, source, observed.Worlds,
                            states.Where(s => s.State == WorldLockState.Released).Select(s => s.World.Path), context.OperationCancellation);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { return Uncoordinated("minerewind.world_identity_unresolved"); }
                }
                if (active.Length == 0 && !_freezes.ContainsKey(folder.FolderId)) return Lease();
                if (active.Length != 1) return Uncoordinated("minerewind.consistency_multiple_active_worlds");
                if (steps is null) return Uncoordinated("minerewind.consistency_raw_source");
                string world;
                try { world = PhysicalWorldDirectory.Resolve(active[0].World.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { return Uncoordinated("minerewind.world_identity_unresolved"); }
                if (_freezes.TryGetValue(folder.FolderId, out var held))
                    return held.World == world && owner.CoordinationClock.GetElapsedTime(held.Started) < LiveReadWindow
                        ? Lease(held) : Uncoordinated("minerewind.coordination_window_expired");
                // A second Source must not claim or thaw another Source's outstanding freeze.
                if (_freezes.Values.Any(f => f.World == world)) return Uncoordinated("minerewind.coordination_busy");
                var started = owner.CoordinationClock.GetTimestamp();
                var deadline = new CancellationTokenSource(LiveReadWindow, owner.CoordinationClock);
                try
                {
                    CorrelatedStepResult result;
                    try
                    {
                        result = await steps.RequestAsync(run.OperationId, folder.FolderId, world,
                            "saveAndFreeze", null, context.OperationCancellation).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !context.OperationCancellation.IsCancellationRequested)
                    {
                        return Uncoordinated("minerewind.consistency_save_timeout");
                    }
                    if (result.StepId == Guid.Empty && result.Outcome == "unavailable")
                    {
                        if (!folderCopy) return Uncoordinated("minerewind.consistency_raw_source");
                        // The Host only returns this receipt for a desktop copy that allows a disk-only read.
                        if (!active[0].World.HasPrimaryMetadata) return Uncoordinated("minerewind.primary_metadata_missing");
                        pending!.RequirePrimaryMetadata(active[0].World.Path);
                        var parent = PhysicalWorldDirectory.Resolve(folder.Path);
                        var relative = Path.GetRelativePath(parent, world).Replace('\\', '/');
                        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                            return Uncoordinated("minerewind.world_identity_unresolved");
                        var diagnostic = AddDiagnostic(folder.FolderId, "minerewind.consistency_raw_source",
                            DiagnosticSeverity.Warning, relative);
                        _uncoordinatedCopies.Add(folder.FolderId, diagnostic);
                        return Lease(diagnostics: [diagnostic]);
                    }
                    if (result.StepId == Guid.Empty || result.Outcome != "frozen")
                        return Uncoordinated("minerewind.consistency_save_timeout");
                    held = new(world, result.StepId, started, deadline);
                    _freezes.Add(folder.FolderId, held);
                    return Lease(held);
                }
                finally
                {
                    if (!_freezes.ContainsKey(folder.FolderId)) deadline.Dispose();
                }
            }
            finally { pending?.Dispose(); _gate.Release(); }

            IConsistencyLease Lease(Freeze? freeze = null, IReadOnlyList<PluginDiagnostic>? diagnostics = null)
            {
                if (pending is not null)
                {
                    _copyGuards.Add(folder.FolderId, pending);
                    pending = null;
                }
                return new MinecraftConsistencyLease(folder.Path, diagnostics ?? [])
                {
                    LiveReadDeadline = freeze?.Deadline.Token ?? default,
                    CaptureCancellation = run.Intent == ConsistencyIntent.Require ? freeze?.Deadline.Token ?? default : default
                };
            }
            IConsistencyLease Uncoordinated(string code) => new MinecraftConsistencyLease(folder.Path, EvidenceLost(folder.FolderId, code));
        }

        public void ReportSourceReadCompleted(Guid folderId) =>
            throw new InvalidOperationException("Correlated Source completion must await continuous freeze evidence.");

        public async ValueTask<IReadOnlyList<PluginDiagnostic>> ReportSourceReadCompletedAsync(Guid folderId, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (!_sealed.Add(folderId)) return _sealFailures.TryGetValue(folderId, out var prior) ? EvidenceLost(folderId, prior) : [];
                _uncoordinatedCopies.Remove(folderId);
                var copyEvidenceLost = folderCopy;
                if (_copyGuards.Remove(folderId, out var guard))
                {
                    using (guard)
                    {
                        try { guard.Validate(cancellationToken); copyEvidenceLost = false; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                        { /* Still thaw the correlated world before reporting the failed seal. */ }
                    }
                }
                if (!_freezes.Remove(folderId, out var held))
                    return copyEvidenceLost ? RejectSeal("minerewind.world_identity_unresolved") : [];
                using (held.Deadline)
                {
                    var inWindow = owner.CoordinationClock.GetElapsedTime(held.Started) < LiveReadWindow;
                    held.Deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    CorrelatedStepResult receipt;
                    try
                    {
                        using var cleanup = folderCopy && cancellationToken.IsCancellationRequested ? new CancellationTokenSource(TimeSpan.FromSeconds(5)) : null;
                        receipt = await steps!.RequestAsync(run.OperationId, folderId, held.World,
                            "thaw", held.StepId, cleanup?.Token ?? cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // A cleanup deadline may expire after the game has already thawed. Keep the failed seal
                        // sticky so a later duplicate completion cannot turn this batch into a successful capture.
                        return RejectSeal("minerewind.freeze_unconfirmed");
                    }
                    if (!inWindow) return RejectSeal("minerewind.coordination_window_expired");
                    if (receipt.StepId == Guid.Empty || receipt.Outcome != "thawed" || !receipt.Continuous)
                        return RejectSeal("minerewind.freeze_unconfirmed");
                    return copyEvidenceLost ? RejectSeal("minerewind.world_identity_unresolved") : [];
                }
            }
            finally { _gate.Release(); }

            IReadOnlyList<PluginDiagnostic> RejectSeal(string code)
            {
                _sealFailures[folderId] = code;
                return EvidenceLost(folderId, code);
            }
        }

        private IReadOnlyList<PluginDiagnostic> EvidenceLost(Guid folderId, string code)
        {
            var diagnostic = AddDiagnostic(folderId, code,
                run.Intent == ConsistencyIntent.Require ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning);
            if (run.Intent == ConsistencyIntent.Require) throw new IOException(code);
            return [diagnostic];
        }

        private PluginDiagnostic AddDiagnostic(Guid folderId, string code, DiagnosticSeverity severity, string? liveWorld = null)
        {
            var id = folderId.ToString("D");
            lock (_diagnostics)
            {
                var existing = _diagnostics.FirstOrDefault(d => d.Code == code && d.Arguments.GetValueOrDefault("folderId") == id);
                if (existing is not null) return existing;
                var diagnostic = liveWorld is null ? Diagnostic(code, severity, "BackupConsistency", ("folderId", id))
                    : Diagnostic(code, severity, "BackupConsistency", ("folderId", id), ("relativeWorldPath", liveWorld));
                _diagnostics.Add(diagnostic);
                return diagnostic;
            }
        }

        public async ValueTask<IReadOnlyList<PluginDiagnostic>> CompleteAsync(BackupRunCoordinationCompletion completion,
            CancellationToken cancellationToken)
        {
            await DisposeAsync().ConfigureAwait(false);
            return Diagnostics;
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed) return;
                _closed = true;
                foreach (var guard in _copyGuards.Values) guard.Dispose();
                _copyGuards.Clear();
                _uncoordinatedCopies.Clear();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                foreach (var (folderId, held) in _freezes)
                {
                    held.Deadline.Dispose();
                    try
                    {
                        var receipt = await steps!.RequestAsync(run.OperationId, folderId, held.World, "thaw", held.StepId, cleanup.Token)
                            .ConfigureAwait(false);
                        if (receipt.StepId == Guid.Empty || receipt.Outcome != "thawed")
                            AddDiagnostic(folderId, "minerewind.freeze_unconfirmed", DiagnosticSeverity.Warning);
                    }
                    catch (Exception)
                    {
                        lock (_diagnostics) _diagnostics.Add(Diagnostic("minerewind.freeze_unconfirmed", DiagnosticSeverity.Warning,
                            "BackupConsistency", ("folderId", folderId.ToString("D"))));
                    }
                }
                _freezes.Clear();
            }
            finally { _gate.Release(); }
        }

        // A released lock probe is only an observation. Hold the existing lock throughout all live reads.
        private sealed class CopyWorldReadGuard : IDisposable
        {
            private readonly BackupCoordinationSource _source;
            private readonly HashSet<string> _worlds;
            private readonly List<MinecraftStoppedWorldLock> _held = [];
            private string? _worldRequiringPrimaryMetadata;

            internal CopyWorldReadGuard(MinecraftSavesPlugin plugin, BackupCoordinationSource source,
                IReadOnlyList<ObservedWorld> worlds, IEnumerable<string> offline, CancellationToken token)
            {
                _source = source;
                _worlds = worlds.Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var path in offline)
                    {
                        token.ThrowIfCancellationRequested();
                        _held.Add(plugin.OpenStoppedWorldLock(path));
                    }
                    Validate(token);
                }
                catch { Dispose(); throw; }
            }

            internal void Validate(CancellationToken token)
            {
                var current = BackupRunSession.Observe(_source, token);
                if (!current.IsComplete || !_worlds.SetEquals(current.Worlds.Select(w => w.Path)))
                    throw new IOException("The worlds within the protected source boundary changed.");
                if (_worldRequiringPrimaryMetadata is { } path && !current.Worlds.Any(w => w.HasPrimaryMetadata
                    && string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The running world is missing level.dat.");
                foreach (var guard in _held) guard.RequireHeld();
            }

            internal void RequirePrimaryMetadata(string path) => _worldRequiringPrimaryMetadata = path;

            public void Dispose()
            {
                foreach (var guard in _held) guard.Dispose();
                _held.Clear();
            }
        }
    }
}
