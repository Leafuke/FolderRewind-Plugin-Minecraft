using FolderRewind.Plugin.Abstractions;

namespace MineRewind.Tests;

public sealed partial class V3VerticalSliceTests
{
    [TestMethod]
    public async Task FolderCopyRequiresExistingOfflineMarkerAndReleasesOnlyAfterSealing()
    {
        using var world = TemporaryWorld.Create();
        var saves = Path.GetDirectoryName(world.WorldPath)!;
        var marker = Path.Combine(world.WorldPath, "session.lock");
        var (config, folder) = Snapshots(saves);
        var fixture = Activate();
        var request = new BackupRunCoordinationRequest(Guid.NewGuid(), config, [new(folder, new SelectedSource("World"))], ConsistencyIntent.Require);
        var acquire = new BackupConsistencyRequest(config, folder, ConsistencyIntent.Require) { CoordinationOnly = true };
        await using var run = await fixture.Plugin.CreateFolderCopySessionAsync(request, fixture.Invocation);
        await Assert.ThrowsAsync<IOException>(async () => await run.AcquireSourceAsync(acquire, fixture.Invocation));
        Assert.IsFalse(File.Exists(marker));
        File.WriteAllBytes(marker, [1, 2, 3]);
        await using var lease = await run.AcquireSourceAsync(acquire, fixture.Invocation);
        Assert.Throws<IOException>(() => AttemptGameOpen(marker));
        // A retry borrows the existing guard and must not classify our own exclusive marker as a running game.
        await using (await run.AcquireSourceAsync(acquire, fixture.Invocation)) { }
        Assert.Throws<IOException>(() => AttemptGameOpen(marker));
        Directory.CreateDirectory(Path.Combine(saves, "Excluded"));
        File.WriteAllText(Path.Combine(saves, "Excluded", "level.dat"), "outside the boundary");
        Assert.IsEmpty(await ((IAsyncSourceReadCompletion)run).ReportSourceReadCompletedAsync(folder.FolderId, default));
        AttemptGameOpen(marker);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(marker));
    }

    [TestMethod]
    public async Task FolderCopyGuardsOfflineSiblingUntilLiveWorldSealsAndRejectsNewWorld()
    {
        using var world = TemporaryWorld.Create();
        using var live = world.AcquireSessionLock();
        var saves = Path.GetDirectoryName(world.WorldPath)!;
        var offline = Directory.CreateDirectory(Path.Combine(saves, "Other")).FullName;
        File.WriteAllText(Path.Combine(offline, "level.dat"), "offline");
        var marker = Path.Combine(offline, "session.lock");
        File.WriteAllBytes(marker, [0]);
        var (config, folder) = Snapshots(saves);
        var fixture = Activate();
        var actions = new List<string>();
        var invocation = fixture.Invocation with { CorrelatedSteps = new PeerSteps((_, _, path, action, _) =>
        {
            Assert.AreEqual(world.WorldPath, path, ignoreCase: true);
            actions.Add(action);
            return new(Guid.NewGuid(), action == "saveAndFreeze" ? "frozen" : "thawed", true);
        }) };
        var request = new BackupRunCoordinationRequest(Guid.NewGuid(), config, [new(folder, new WholeSource())], ConsistencyIntent.Require);
        await using var run = await fixture.Plugin.CreateFolderCopySessionAsync(request, invocation);
        await using var lease = await run.AcquireSourceAsync(new(config, folder, ConsistencyIntent.Require) { CoordinationOnly = true }, invocation);
        Assert.Throws<IOException>(() => AttemptGameOpen(marker));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(saves, "New")).FullName, "level.dat"), "appeared");
        var sealing = (IAsyncSourceReadCompletion)run;
        await Assert.ThrowsAsync<IOException>(async () => await sealing.ReportSourceReadCompletedAsync(folder.FolderId, default));
        await Assert.ThrowsAsync<IOException>(async () => await sealing.ReportSourceReadCompletedAsync(folder.FolderId, default));
        CollectionAssert.AreEqual(new[] { "saveAndFreeze", "thaw" }, actions);
        AttemptGameOpen(marker);
    }

    [TestMethod]
    [DataRow("unavailable", true, true)]
    [DataRow("unavailable", false, false)]
    [DataRow("expired", true, false)]
    public async Task FolderCopyUsesDiskOnlyEvidenceOnlyWhenTheHostDidNotPublishASave(string outcome, bool hasPrimary, bool canRead)
    {
        using var world = TemporaryWorld.Create();
        using var live = world.AcquireSessionLock();
        if (!hasPrimary) File.Move(Path.Combine(world.WorldPath, "level.dat"), Path.Combine(world.WorldPath, "level.dat_old"));
        var saves = Path.GetDirectoryName(world.WorldPath)!;
        var offline = Directory.CreateDirectory(Path.Combine(saves, "Other")).FullName;
        File.WriteAllText(Path.Combine(offline, "level.dat"), "offline");
        var marker = Path.Combine(offline, "session.lock");
        File.WriteAllBytes(marker, [0]);
        var (config, folder) = Snapshots(saves);
        var fixture = Activate();
        var actions = new List<string>();
        var invocation = fixture.Invocation with { CorrelatedSteps = new PeerSteps((_, _, _, action, _) =>
        {
            actions.Add(action);
            return new(Guid.Empty, outcome);
        }) };
        var request = new BackupRunCoordinationRequest(Guid.NewGuid(), config, [new(folder, new WholeSource())], ConsistencyIntent.Require);
        await using var run = await fixture.Plugin.CreateFolderCopySessionAsync(request, invocation);
        var acquire = new BackupConsistencyRequest(config, folder, ConsistencyIntent.Require) { CoordinationOnly = true };
        if (canRead)
        {
            await using var lease = await run.AcquireSourceAsync(acquire, invocation);
            var warning = lease.Diagnostics.Single(d => d.Code == "minerewind.consistency_raw_source");
            Assert.AreEqual(DiagnosticSeverity.Warning, warning.Severity);
            Assert.AreEqual("World", warning.Arguments["relativeWorldPath"]);
            await using (var retry = await run.AcquireSourceAsync(acquire, invocation))
                Assert.AreSame(warning, retry.Diagnostics.Single(d => d.Code == warning.Code));
            Assert.Throws<IOException>(() => AttemptGameOpen(marker));
            Assert.IsEmpty(await ((IAsyncSourceReadCompletion)run).ReportSourceReadCompletedAsync(folder.FolderId, default));
        }
        else await Assert.ThrowsAsync<IOException>(async () => await run.AcquireSourceAsync(acquire, invocation));
        AttemptGameOpen(marker);
        CollectionAssert.AreEqual(new[] { "saveAndFreeze" }, actions);
    }

    [TestMethod]
    public async Task AbandonedFolderCopyReleasesOfflineGuardsAndLegacyRunsKeepTheirExistingPolicy()
    {
        using var world = TemporaryWorld.Create();
        var marker = Path.Combine(world.WorldPath, "session.lock");
        File.WriteAllBytes(marker, [0]);
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);
        var request = new BackupRunCoordinationRequest(Guid.NewGuid(), config, [new(folder, new WholeSource())], ConsistencyIntent.Require);
        var acquire = new BackupConsistencyRequest(config, folder, ConsistencyIntent.Require) { CoordinationOnly = true };
        var invocation = fixture.Invocation with { CorrelatedSteps = new PeerSteps((_, _, _, _, _) => throw new AssertFailedException()) };
        await using (var legacy = await fixture.Plugin.CreateSessionAsync(request, invocation))
        await using (await legacy.AcquireSourceAsync(acquire, invocation))
            AttemptGameOpen(marker);
        await using (var copy = await fixture.Plugin.CreateFolderCopySessionAsync(request, invocation))
        await using (await copy.AcquireSourceAsync(acquire, invocation))
            Assert.Throws<IOException>(() => AttemptGameOpen(marker));
        AttemptGameOpen(marker);
    }
}
