using System.Text.Json;
using fNbt;
using FolderRewind.Plugin.Abstractions;
using V3Plugin = MineRewind.MinecraftSavesPlugin;

namespace MineRewind.Tests;

[TestClass]
public sealed partial class V3VerticalSliceTests
{
    private static readonly PluginId PluginId = new(V3Plugin.PluginIdentity);
    private static readonly ConfigKindRef Kind = new(new OwnerId(V3Plugin.PluginIdentity), V3Plugin.MinecraftKindIdentity);

    [TestMethod]
    public async Task DiscoveryReturnsDraftAndNeverMutatesHostConfiguration()
    {
        using var world = TemporaryWorld.Create();
        var fixture = Activate();

        var result = await fixture.Plugin.DiscoverAsync(
            new DiscoveryRequest([world.Root]),
            fixture.Invocation);

        Assert.HasCount(1, result.Candidates);
        var draft = result.Candidates[0].ConfigDrafts.Single();
        Assert.AreEqual(Kind, draft.Kind);
        Assert.AreEqual(world.WorldPath, draft.Folders.Single().Path);
        Assert.IsEmpty(fixture.Services.Configs.FindRequests);
    }

    [TestMethod]
    public async Task DiscoveryCatalogMapsWorldCandidatesToMinecraftJava()
    {
        using var world = TemporaryWorld.Create();
        var fixture = Activate();
        var catalog = (IDiscoveryDefinitionCatalog)fixture.Plugin;

        var result = await fixture.Plugin.DiscoverAsync(
            new DiscoveryRequest([world.Root]),
            fixture.Invocation);

        var definition = catalog.Definitions.Single(value => value.DefinitionId == V3Plugin.MinecraftDefinitionIdentity);
        Assert.AreEqual(V3Plugin.MinecraftDefinitionIdentity, definition.DefinitionId);
        Assert.AreEqual("Minecraft: Java Edition", definition.DisplayName);
        Assert.AreEqual(V3Plugin.MinecraftDefinitionIdentity, catalog.ResolveDefinitionId(result.Candidates.Single()));
        Assert.AreNotEqual(V3Plugin.MinecraftDefinitionIdentity, result.Candidates.Single().CandidateId);
    }

    [TestMethod]
    public async Task DiscoveryGroupsMultipleWorldsIntoOneStableInstanceCandidate()
    {
        using var world = TemporaryWorld.Create();
        var secondWorld = Path.Combine(world.Root, ".minecraft", "saves", "World 2");
        Directory.CreateDirectory(secondWorld);
        File.WriteAllText(Path.Combine(secondWorld, "level.dat"), "fixture");
        var fixture = Activate();

        var first = await fixture.Plugin.DiscoverAsync(
            new DiscoveryRequest([world.Root]),
            fixture.Invocation);
        var second = await fixture.Plugin.DiscoverAsync(
            new DiscoveryRequest([world.Root + Path.DirectorySeparatorChar]),
            fixture.Invocation);

        Assert.HasCount(1, first.Candidates);
        CollectionAssert.AreEquivalent(
            first.Candidates.Select(candidate => candidate.CandidateId).ToArray(),
            second.Candidates.Select(candidate => candidate.CandidateId).ToArray());
        var draft = first.Candidates.Single().ConfigDrafts.Single();
        Assert.HasCount(2, draft.Folders);
        CollectionAssert.AreEquivalent(
            new[] { world.WorldPath, Path.GetFullPath(secondWorld) },
            draft.Folders.Select(folder => folder.Path).ToArray());
    }

    [TestMethod]
    public async Task ConsistencyLeaseUsesCoordinatedSourceBeforeHostCapture()
    {
        using var world = TemporaryWorld.Create();
        using var sessionLock = world.AcquireSessionLock();
        var fixture = Activate();
        fixture.Services.KnotLink.OnSendAsync = async (eventName, _, _) =>
        {
            if (eventName == "handshake")
            {
                await fixture.Plugin.ExecuteAsync(
                    "HANDSHAKE_RESPONSE",
                    new Dictionary<string, string> { ["mod_version"] = "3.0.0" },
                    fixture.Invocation);
            }
            else if (eventName == "pre_hot_backup")
            {
                await fixture.Plugin.ExecuteAsync(
                    "WORLD_SAVED",
                    new Dictionary<string, string>(),
                    fixture.Invocation);
            }
        };
        var (config, folder) = Snapshots(world.WorldPath);

        var lease = await fixture.Plugin.AcquireAsync(
            new BackupConsistencyRequest(config, folder, ConsistencyIntent.Prefer) { CoordinationOnly = true },
            fixture.Invocation);

        var snapshotPath = lease.SourcePath;
        Assert.AreEqual(world.WorldPath, snapshotPath);
        Assert.IsFalse(lease.IsStableSourceView);
        Assert.IsTrue(File.Exists(Path.Combine(snapshotPath, "level.dat")));
        CollectionAssert.AreEqual(
            new[] { "handshake", "handshake_ack", "pre_hot_backup" },
            fixture.Services.KnotLink.Events.Select(value => value.Name).ToArray());
        Assert.IsEmpty(lease.Diagnostics);
        await lease.DisposeAsync();
        Assert.IsTrue(Directory.Exists(snapshotPath));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MergeCoordinatesOnlyAffectedWorlds(bool includeActiveWorlds)
    {
        using var first = TemporaryWorld.Create();
        using var second = TemporaryWorld.Create();
        using var inactive = TemporaryWorld.Create();
        using var firstLock = first.AcquireSessionLock();
        using var secondLock = second.AcquireSessionLock();
        var fixture = Activate();
        var (config, firstFolder) = Snapshots(first.WorldPath);
        var (_, secondFolder) = Snapshots(second.WorldPath);
        var (_, inactiveFolder) = Snapshots(inactive.WorldPath);
        var calls = 0;
        var result = await fixture.Plugin.CoordinateAsync(new RestoreCoordinatorRequest(config,
            includeActiveWorlds ? [firstFolder, secondFolder] : [inactiveFolder], "merge", Guid.NewGuid(),
            WorkspaceOperationKind.Merge, _ => { calls++; return ValueTask.FromResult(OperationOutcome.Success); }), fixture.Invocation);
        Assert.AreEqual(includeActiveWorlds ? OperationOutcome.Blocked : OperationOutcome.Success, result.Outcome);
        Assert.AreEqual(includeActiveWorlds ? 0 : 1, calls);
        Assert.IsFalse(fixture.Services.KnotLink.Events.Any(e => e.Name is "pre_hot_restore" or "rejoin_world"));
        Assert.IsEmpty(fixture.Services.Backups.Requests);
    }

    [TestMethod]
    public async Task IncompatibleCompanionFallsBackWithWarningForPreferredBackupConsistency()
    {
        using var world = TemporaryWorld.Create();
        using var sessionLock = world.AcquireSessionLock();
        var fixture = Activate();
        fixture.Services.KnotLink.OnSendAsync = async (eventName, _, _) =>
        {
            if (eventName != "handshake") return;
            await fixture.Plugin.ExecuteAsync(
                "HANDSHAKE_RESPONSE",
                new Dictionary<string, string> { ["mod_version"] = "2.9.9" },
                fixture.Invocation);
        };
        var (config, folder) = Snapshots(world.WorldPath);

        await using var lease = await fixture.Plugin.AcquireAsync(
            new BackupConsistencyRequest(config, folder, ConsistencyIntent.Prefer) { CoordinationOnly = true },
            fixture.Invocation);

        Assert.IsTrue(lease.Diagnostics.Any(value =>
            value.Code == "minerewind.consistency_handshake_unavailable"));
        CollectionAssert.AreEqual(
            new[] { "handshake", "handshake_ack" },
            fixture.Services.KnotLink.Events.Select(value => value.Name).ToArray());
    }

    [TestMethod]
    public async Task RestoreCoordinatorRunsContinuationOnceAndRejoinsWithoutOwningHostSafetyBackup()
    {
        using var world = TemporaryWorld.Create();
        using var sessionLock = world.AcquireSessionLock();
        var fixture = Activate();
        fixture.Services.KnotLink.OnSendAsync = async (eventName, _, _) =>
        {
            if (eventName == "handshake")
            {
                await fixture.Plugin.ExecuteAsync(
                    "HANDSHAKE_RESPONSE",
                    new Dictionary<string, string> { ["mod_version"] = "3.0.0" },
                    fixture.Invocation);
            }
            else if (eventName == "pre_hot_restore")
            {
                sessionLock.Dispose();
                await fixture.Plugin.ExecuteAsync(
                    "WORLD_SAVE_AND_EXIT_COMPLETE",
                    new Dictionary<string, string>(),
                    fixture.Invocation);
            }
            else if (eventName == "rejoin_world")
            {
                await fixture.Plugin.ExecuteAsync(
                    "REJOIN_RESULT",
                    new Dictionary<string, string> { ["result"] = "success" },
                    fixture.Invocation);
            }
        };
        var (config, folder) = Snapshots(world.WorldPath);
        var mutationCalls = 0;

        var result = await fixture.Plugin.CoordinateAsync(
            new RestoreCoordinatorRequest(
                config,
                [folder],
                "history",
                Guid.NewGuid(), WorkspaceOperationKind.Restore,
                _ =>
                {
                    mutationCalls++;
                    return ValueTask.FromResult(OperationOutcome.Success);
                }),
            fixture.Invocation);

        Assert.AreEqual(OperationOutcome.Success, result.Outcome);
        Assert.AreEqual(1, mutationCalls);
        Assert.IsEmpty(fixture.Services.Backups.Requests);
        CollectionAssert.AreEqual(
            new[]
            {
                "handshake",
                "handshake_ack",
                "pre_hot_restore",
                "restore_finished",
                "rejoin_world",
                "hot_restore_complete"
            },
            fixture.Services.KnotLink.Events.Select(value => value.Name).ToArray());
        var restoreFinished = fixture.Services.KnotLink.Events.Single(value => value.Name == "restore_finished");
        var rejoinWorld = fixture.Services.KnotLink.Events.Single(value => value.Name == "rejoin_world");
        var hotRestoreComplete = fixture.Services.KnotLink.Events.Single(value => value.Name == "hot_restore_complete");
        Assert.AreEqual("success", restoreFinished.Arguments["status"]);
        Assert.IsGreaterThanOrEqualTo(
            TimeSpan.FromMilliseconds(2_800),
            rejoinWorld.SentAt - restoreFinished.SentAt,
            "rejoin_world 必须等待模组完成退出世界后的状态切换，不能紧跟 restore_finished 发送。");
        Assert.AreEqual("full_success", hotRestoreComplete.Arguments["status"]);
    }

    [TestMethod]
    [DataRow(OperationOutcome.Failed, true, WorkspaceOperationKind.Restore)]
    [DataRow(OperationOutcome.Success, true, WorkspaceOperationKind.Merge)]
    [DataRow(OperationOutcome.RecoveryRequired, false, WorkspaceOperationKind.Merge)]
    [DataRow(OperationOutcome.CommittedRecoveryRequired, false, WorkspaceOperationKind.Merge)]
    [DataRow(OperationOutcome.RecoveryRequired, false, WorkspaceOperationKind.Restore)]
    [DataRow(OperationOutcome.CommittedRecoveryRequired, false, WorkspaceOperationKind.Restore)]
    public async Task RecoveryStateControlsRejoinForSecondAffectedWorld(OperationOutcome mutationOutcome, bool shouldRejoin, WorkspaceOperationKind operation)
    {
        using var world = TemporaryWorld.Create();
        using var sessionLock = world.AcquireSessionLock();
        var services = new FakeHostServices();
        var fixture = Activate(services);
        fixture.Services.KnotLink.OnSendAsync = async (eventName, _, _) =>
        {
            if (eventName == "handshake")
            {
                await fixture.Plugin.ExecuteAsync(
                    "HANDSHAKE_RESPONSE",
                    new Dictionary<string, string> { ["mod_version"] = "3.0.0" },
                    fixture.Invocation);
            }
            else if (eventName == "pre_hot_restore")
            {
                sessionLock.Dispose();
                await fixture.Plugin.ExecuteAsync(
                    "WORLD_SAVE_AND_EXIT_COMPLETE",
                    new Dictionary<string, string>(),
                    fixture.Invocation);
            }
            else if (eventName == "rejoin_world")
            {
                await fixture.Plugin.ExecuteAsync(
                    "REJOIN_RESULT",
                    new Dictionary<string, string> { ["result"] = "success" },
                    fixture.Invocation);
            }
        };
        using var inactiveWorld = TemporaryWorld.Create();
        var (_, inactiveFolder) = Snapshots(inactiveWorld.WorldPath);
        var (config, folder) = Snapshots(world.WorldPath);
        var mutationCalls = 0;

        var result = await fixture.Plugin.CoordinateAsync(
            new RestoreCoordinatorRequest(
                config,
                [inactiveFolder, folder],
                "history",
                Guid.NewGuid(), operation,
                _ =>
                {
                    mutationCalls++;
                    return ValueTask.FromResult(mutationOutcome);
                }),
            fixture.Invocation);

        Assert.AreEqual(mutationOutcome, result.Outcome);
        Assert.AreEqual(1, mutationCalls);
        Assert.AreEqual(shouldRejoin, fixture.Services.KnotLink.Events.Any(value => value.Name == "rejoin_world"));
    }

    [TestMethod]
    public async Task IncompatibleCompanionBlocksActiveRestoreBeforeMutation()
    {
        using var world = TemporaryWorld.Create();
        using var sessionLock = world.AcquireSessionLock();
        var fixture = Activate();
        fixture.Services.KnotLink.OnSendAsync = async (eventName, _, _) =>
        {
            if (eventName != "handshake") return;
            await fixture.Plugin.ExecuteAsync(
                "HANDSHAKE_RESPONSE",
                new Dictionary<string, string> { ["mod_version"] = "2.9.9" },
                fixture.Invocation);
        };
        var (config, folder) = Snapshots(world.WorldPath);
        var mutationCalls = 0;

        var result = await fixture.Plugin.CoordinateAsync(
            new RestoreCoordinatorRequest(
                config,
                [folder],
                "history",
                Guid.NewGuid(), WorkspaceOperationKind.Restore,
                _ =>
                {
                    mutationCalls++;
                    return ValueTask.FromResult(OperationOutcome.Success);
                }),
            fixture.Invocation);

        Assert.AreEqual(OperationOutcome.Blocked, result.Outcome);
        Assert.AreEqual(0, mutationCalls);
        CollectionAssert.AreEqual(
            new[] { "handshake", "handshake_ack", "restore_cancelled" },
            fixture.Services.KnotLink.Events.Select(value => value.Name).ToArray());
    }

    [TestMethod]
    public async Task WarningMutationRemainsVisible()
    {
        using var world = TemporaryWorld.Create();
        var services = new FakeHostServices();
        var fixture = Activate(services);
        var (config, folder) = Snapshots(world.WorldPath);

        var result = await fixture.Plugin.CoordinateAsync(
            new RestoreCoordinatorRequest(
                config,
                [folder],
                "history",
                Guid.NewGuid(), WorkspaceOperationKind.Restore,
                _ => ValueTask.FromResult(OperationOutcome.SuccessWithWarnings)),
            fixture.Invocation);

        Assert.AreEqual(OperationOutcome.SuccessWithWarnings, result.Outcome);
    }

    [TestMethod]
    public async Task SelectedRegionsScopeProducesPartialWorldPatterns()
    {
        using var world = TemporaryWorld.Create();
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);

        var result = await fixture.Plugin.ResolveAsync(
            new BackupScopeRequest(
                config,
                folder,
                new BackupScopeId(new OwnerId(V3Plugin.PluginIdentity), "selected-regions"),
                Arguments(("regions", "0,0;-1,2"))),
            fixture.Invocation);

        Assert.AreEqual(OperationReadiness.Ready, result.Readiness);
        Assert.Contains("region/r.0.0.mca", result.IncludePatterns);
        Assert.Contains("poi/r.-1.2.mca", result.IncludePatterns);
        Assert.Contains("region/c.*.*.mcc", result.IncludePatterns);
        Assert.Contains("playerdata", result.IncludePatterns);
    }

    [TestMethod]
    public async Task FilePolicyExcludesLiveLockAndKnownDerivedCaches()
    {
        using var world = TemporaryWorld.Create();
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);

        var result = await fixture.Plugin.ResolveAsync(
            new FilePolicyRequest(config, folder),
            fixture.Invocation);

        Assert.Contains(new PathFilterRule("session.lock", PathFilterTarget.File), result.TypedRequiredExclusions);
        Assert.Contains(new PathFilterRule("voxy", PathFilterTarget.Directory), result.TypedRequiredExclusions);
    }

    [TestMethod]
    public async Task MetadataReadsLevelDatDomainFields()
    {
        using var world = TemporaryWorld.Create();
        WriteLegacyLevelDat(world.WorldPath, "NBT World", gameType: 1, seed: 8675309, xpLevel: 7);
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);

        var result = await fixture.Plugin.ReadAsync(
            new FolderMetadataRequest(config, folder),
            fixture.Invocation);

        var fields = result.Fields.ToDictionary(field => field.Key, StringComparer.Ordinal);
        Assert.AreEqual("NBT World", fields["worldName"].Value.Default);
        Assert.AreEqual("World name", fields["worldName"].DisplayName.Default);
        Assert.AreEqual("世界名称", fields["worldName"].DisplayName.Translations["zh-CN"]);
        Assert.AreEqual("Creative", fields["gameMode"].Value.Default);
        Assert.AreEqual("创造模式", fields["gameMode"].Value.Translations["zh-CN"]);
        Assert.AreEqual("8675309", fields["seed"].Value.Default);
        Assert.AreEqual("Yes", fields["hasPlayerData"].Value.Default);
        Assert.AreEqual("是", fields["hasPlayerData"].Value.Translations["zh-CN"]);
        Assert.AreEqual("Legacy (< 26.1)", fields["worldFormat"].Value.Default);
        Assert.AreEqual("旧版 (< 26.1)", fields["worldFormat"].Value.Translations["zh-CN"]);
        Assert.Contains("regionFileCount", fields.Keys);
        Assert.IsEmpty(result.Diagnostics);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorldDetailsReadComplexModdedLevelDat(bool standalone)
    {
        using var world = TemporaryWorld.Create();
        WriteLegacyLevelDat(world.WorldPath, "Modded World", gameType: 1, seed: 8675309, xpLevel: 7,
            configureData: data => AddModdedWorldData(data, depth: 102, listCount: 175_711));
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);
        var result = standalone
            ? await fixture.Plugin.InspectFolderAsync(world.WorldPath, fixture.Invocation)
            : await fixture.Plugin.ReadAsync(new FolderMetadataRequest(config, folder), fixture.Invocation);

        var fields = result.Fields.ToDictionary(field => field.Key, StringComparer.Ordinal);
        Assert.AreEqual("Modded World", fields["worldName"].Value.Default);
        Assert.AreEqual("创造模式", fields["gameMode"].Value.Translations["zh-CN"]);
        Assert.AreEqual("4321", fields["dataVersion"].Value.Default);
        Assert.AreEqual("8675309", fields["seed"].Value.Default);
        Assert.IsEmpty(result.Diagnostics);
    }

    [TestMethod]
    [DataRow(129, 0, "nbt_depth_limit")]
    [DataRow(2, 250_001, "nbt_tag_count_limit")]
    [DataRow(0, 0, "level_dat_invalid")]
    public async Task WorldDetailsExplainNbtReadFailuresAndKeepOtherFields(int depth, int listCount, string reason)
    {
        using var world = TemporaryWorld.Create();
        if (depth == 0)
            File.WriteAllText(Path.Combine(world.WorldPath, "level.dat"), "not NBT");
        else
            WriteLegacyLevelDat(world.WorldPath, "Modded World", gameType: 1, seed: 8675309, xpLevel: 7,
                configureData: data => AddModdedWorldData(data, depth, listCount));
        var fixture = Activate();
        var result = await fixture.Plugin.InspectFolderAsync(world.WorldPath, fixture.Invocation);
        var diagnostic = result.Diagnostics.Single();

        Assert.AreEqual("minerewind.metadata_" + reason, diagnostic.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("en-US", diagnostic.Arguments.Keys);
        Assert.Contains("zh-CN", diagnostic.Arguments.Keys);
        Assert.Contains("regionFileCount", result.Fields.Select(field => field.Key));
    }

    [TestMethod]
    public async Task CommandsRouteThroughHostBackupAndRestoreServices()
    {
        var fixture = Activate();
        var folderId = Guid.NewGuid();
        var backup = await fixture.Plugin.ExecuteAsync(
            new PluginCommandRequest(
                new PluginCommandId(PluginId, "hotbackup.active-world"),
                Arguments(("configId", "config"), ("folderId", folderId.ToString("D")))),
            fixture.Invocation);
        var restore = await fixture.Plugin.ExecuteAsync(
            new PluginCommandRequest(
                new PluginCommandId(PluginId, "hotrestore.active-world"),
                Arguments(
                    ("configId", "config"),
                    ("folderId", folderId.ToString("D")),
                    ("historyItemId", "history"))),
            fixture.Invocation);

        Assert.AreEqual(OperationOutcome.Success, backup.Outcome);
        Assert.AreEqual(OperationOutcome.Success, restore.Outcome);
        Assert.HasCount(1, fixture.Services.Backups.Requests);
        Assert.AreEqual(string.Empty, fixture.Services.Backups.Requests.Single().Options.Comment);
        Assert.HasCount(1, fixture.Services.Restores.Requests);
    }

    [TestMethod]
    [DataRow(OperationOutcome.Failed)]
    [DataRow(OperationOutcome.Blocked)]
    [DataRow(OperationOutcome.Canceled)]
    public async Task HotBackupCommandPreservesNonSuccessHostOutcome(OperationOutcome hostOutcome)
    {
        var services = new FakeHostServices();
        services.Backups.NextOutcome = hostOutcome;
        var fixture = Activate(services);

        var result = await fixture.Plugin.ExecuteAsync(
            new PluginCommandRequest(
                new PluginCommandId(PluginId, "hotbackup.active-world"),
                Arguments(("configId", "config"))),
            fixture.Invocation);

        Assert.AreEqual(hostOutcome, result.Outcome);
        Assert.AreNotEqual(OperationOutcome.NoChanges, result.Outcome);
    }

    [TestMethod]
    public async Task DefaultHotkeyRestoreUsesSemanticQuickRestoreWithoutHistoryQuery()
    {
        using var world = TemporaryWorld.Create();
        File.WriteAllBytes(Path.Combine(world.WorldPath, "session.lock"), [0]);
        using var sessionLock = new FileStream(
            Path.Combine(world.WorldPath, "session.lock"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        var fixture = Activate();
        var (config, folder) = Snapshots(world.WorldPath);
        fixture.Services.Configs.QueryResults.Add(config);
        var backup = await fixture.Plugin.ExecuteAsync(
            new PluginCommandRequest(
                new PluginCommandId(PluginId, "hotbackup.active-world"),
                new Dictionary<string, JsonElement>()),
            fixture.Invocation);
        var restore = await fixture.Plugin.ExecuteAsync(
            new PluginCommandRequest(
                new PluginCommandId(PluginId, "hotrestore.active-world"),
                new Dictionary<string, JsonElement>()),
            fixture.Invocation);

        Assert.AreEqual(OperationOutcome.Success, backup.Outcome);
        Assert.AreEqual(OperationOutcome.Success, restore.Outcome);
        Assert.AreEqual(folder.FolderId, fixture.Services.Backups.Requests.Single().FolderId);
        Assert.AreEqual(folder.FolderId, fixture.Services.Restores.QuickRequests.Single().FolderId);
        Assert.HasCount(0, fixture.Services.Restores.Requests);
        Assert.AreEqual(0, fixture.Services.History.QueryCount);
    }

    [TestMethod]
    public void CommandDescriptorsDeclareTheArgumentsConsumedAtRuntime()
    {
        var plugin = new V3Plugin();
        var backup = plugin.Commands.Single(command => command.Id.CommandId == "hotbackup.active-world");
        var restore = plugin.Commands.Single(command => command.Id.CommandId == "hotrestore.active-world");

        CollectionAssert.AreEquivalent(
            new[] { "configId", "folderId" },
            backup.ArgumentSchema.GetProperty("properties").EnumerateObject().Select(value => value.Name).ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "configId", "folderId", "historyItemId" },
            restore.ArgumentSchema.GetProperty("properties").EnumerateObject().Select(value => value.Name).ToArray());
        Assert.AreEqual("Alt+Ctrl+S", backup.DefaultHotkey);
        Assert.AreEqual("Alt+Ctrl+Z", restore.DefaultHotkey);
        Assert.IsTrue(backup.IsGlobalHotkey);
        Assert.IsTrue(restore.IsGlobalHotkey);
    }

    [TestMethod]
    public async Task SchemaZeroProviderStateMigratesWithoutInterpretation()
    {
        var fixture = Activate();
        var location = new ProviderStateLocation("config", null);
        var data = Json("{\"MinecraftVersion\":\"1.21.8\",\"Future\":42}");

        var patch = await fixture.Plugin.MigrateAsync(
            new ProviderStateSnapshot(location, new StateOwnerId(V3Plugin.StateOwnerIdentity), 0, data),
            fixture.Invocation);

        Assert.AreEqual(location, patch.Location);
        Assert.AreEqual(1, patch.SchemaVersion);
        Assert.AreEqual(42, patch.Data.GetProperty("Future").GetInt32());
    }

    [TestMethod]
    public async Task StartupReconciliationFillsEachMatchingCollectionIndependently()
    {
        using var fixture = new DiscoveryFixtureTests.DiscoveryFixture();
        var worlds = new[] { "A", "B", "C" }.Select(n => fixture.World("game/saves/" + n)).ToArray();
        fixture.World("game/versions/other/saves/D");
        Directory.CreateDirectory(fixture.PathOf("game/mods"));
        var plugin = new V3Plugin();
        var registration = new FakeActivationContext(false);
        await plugin.ActivateAsync(registration, default);
        var capability = registration.Capabilities.OfType<IConfigReconciliationCapability>().Single(c => c.Kind == Kind);
        var invocation = new PluginInvocationContext(PluginId, new FakeHostServices(), default, default);
        foreach (var existing in worlds.Take(2))
        {
            var (config, _) = Snapshots(existing);
            var proposal = await capability.ProposeAsync(new(config, "startup"), invocation);
            CollectionAssert.AreEquivalent(worlds.Except([existing]).ToArray(),
                proposal!.Changes.Cast<AddFolderChange>().Select(c => c.Folder.Path).ToArray());
            Assert.AreEqual(config.Revision, proposal.ExpectedRevision);
        }
        var covered = Snapshots(fixture.PathOf("game/saves")).Config;
        Assert.IsNull(await capability.ProposeAsync(new(covered, "startup"), invocation));
    }

    [TestMethod]
    public async Task ManualDiscoveryWithStartupDisabledKeepsWorldsAndModsDistinct()
    {
        using var fixture = new DiscoveryFixtureTests.DiscoveryFixture();
        var world = fixture.World("instance/saves/World");
        var mods = Directory.CreateDirectory(fixture.PathOf("instance/mods")).FullName;
        var plugin = new V3Plugin();
        var registration = new FakeActivationContext(false, autoDiscoverSaves: false);
        await plugin.ActivateAsync(registration, default);
        var invocation = new PluginInvocationContext(PluginId, new FakeHostServices(), default, default);
        var result = await plugin.DiscoverAsync(new([fixture.PathOf("instance")]), invocation);
        var candidate = result.Candidates.Single();
        var draft = candidate.ConfigDrafts.Single();
        Assert.AreEqual(fixture.PathOf("instance/saves"), candidate.CollectionRoot);
        Assert.IsFalse(draft.Folders.Single(f => f.Path == world).IsAuxiliary);
        Assert.IsTrue(draft.Folders.Single(f => f.Path == mods).IsAuxiliary);

        // The only managed world was removed. The original instance still supplies the collection identity.
        var (original, _) = Snapshots(mods);
        var config = original with { ProviderStates = draft.ProviderStates.ToDictionary(pair => pair.Key,
            pair => new ProviderStateSnapshot(new(original.ConfigId, null), pair.Key, pair.Value.SchemaVersion, pair.Value.Data)) };
        var supplement = registration.Capabilities.OfType<IConfigReconciliationCapability>().Single(c => c.Kind == Kind);
        var proposal = await supplement.ProposeAsync(new(config, "startup"), invocation);
        Assert.AreEqual(world, ((AddFolderChange)proposal!.Changes.Single()).Folder.Path);
    }

    [TestMethod]
    public async Task ComparisonReportsNewSessionMarkerWithoutWritingToDownloadedWorld()
    {
        using var fixture = new DiscoveryFixtureTests.DiscoveryFixture();
        var world = fixture.World("download");
        var active = Activate();
        var marker = Path.Combine(world, "session.lock");
        var result = await active.Plugin.ProtectComparisonInputAsync(world, active.Invocation);
        await using var guard = result.Lease!;
        Assert.AreEqual(StoppedSourceState.Stopped, result.Check.State);
        Assert.IsFalse(File.Exists(marker));
        File.WriteAllText(marker, "game entered");
        Assert.AreEqual(StoppedSourceState.Unknown, (await guard.RevalidateAsync(default)).State);
    }

    private static ActivatedFixture Activate(FakeHostServices? services = null, bool preservePlayerData = false)
    {
        services ??= new FakeHostServices();
        var plugin = new V3Plugin();
        var activation = new FakeActivationContext(preservePlayerData);
        plugin.ActivateAsync(activation, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Assert.IsTrue(activation.Capabilities.Contains(plugin));
        return new ActivatedFixture(
            plugin,
            services,
            new PluginInvocationContext(PluginId, services, CancellationToken.None, CancellationToken.None));
    }

    private static (ConfigSnapshot Config, FolderSnapshot Folder) Snapshots(string worldPath)
    {
        var folder = new FolderSnapshot(
            Guid.NewGuid(),
            worldPath,
            Path.GetFileName(worldPath),
            new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        var config = new ConfigSnapshot(
            "config",
            new ConfigRevision("revision-1"),
            Kind,
            "Minecraft",
            [folder],
            new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        return (config, folder);
    }

    private static IReadOnlyDictionary<string, JsonElement> Arguments(params (string Key, string Value)[] arguments)
        => arguments.ToDictionary(value => value.Key, value => Json(JsonSerializer.Serialize(value.Value)));

    private static JsonElement Json(string json)
        => JsonDocument.Parse(json).RootElement.Clone();

    private static void WriteLegacyLevelDat(
        string worldPath,
        string levelName,
        int gameType,
        long seed,
        int xpLevel,
        Action<NbtCompound>? configureData = null)
    {
        var player = new NbtCompound("Player")
        {
            new NbtInt("XpLevel", xpLevel),
            new NbtList("Inventory", NbtTagType.Compound),
            new NbtList("Pos", NbtTagType.Double)
            {
                new NbtDouble(1),
                new NbtDouble(64),
                new NbtDouble(1)
            }
        };
        var data = new NbtCompound("Data")
        {
            new NbtString("LevelName", levelName),
            new NbtInt("GameType", gameType),
            new NbtLong("RandomSeed", seed),
            new NbtLong("Time", 24000),
            new NbtLong("DayTime", 12000),
            new NbtLong("LastPlayed", 123456789),
            new NbtInt("DataVersion", 4321),
            player
        };
        configureData?.Invoke(data);
        var file = new NbtFile(new NbtCompound(string.Empty) { data });
        file.SaveToFile(Path.Combine(worldPath, "level.dat"), NbtCompression.GZip);
    }

    private static void AddModdedWorldData(NbtCompound data, int depth, int listCount)
    {
        var parent = data;
        for (var currentDepth = 2; currentDepth < depth; currentDepth++)
        {
            var child = new NbtCompound("mod_data");
            parent.Add(child);
            parent = child;
        }
        if (listCount > 0)
        {
            var entries = new NbtList("mod_entries", NbtTagType.Int);
            for (var entry = 0; entry < listCount; entry++) entries.Add(new NbtInt(entry));
            data.Add(entries);
        }
    }

    private sealed record ActivatedFixture(
        V3Plugin Plugin,
        FakeHostServices Services,
        PluginInvocationContext Invocation);

    private sealed class FakeActivationContext : IPluginActivationContext
    {
        public FakeActivationContext(bool preservePlayerData, bool autoDiscoverSaves = true)
        {
            Settings = new PluginSettingsSnapshot(
                V3VerticalSliceTests.PluginId,
                new Dictionary<string, JsonElement>
                {
                    ["AutoDiscoverSaves"] = Json(autoDiscoverSaves ? "true" : "false"),
                    ["PreservePlayerData"] = Json(preservePlayerData ? "true" : "false")
                });
        }

        public PluginId PluginId => V3VerticalSliceTests.PluginId;
        public PluginSettingsSnapshot Settings { get; }
        public IReadOnlyList<ConfigSnapshot> Configs => Array.Empty<ConfigSnapshot>();
        public List<IPluginCapability> Capabilities { get; } = [];

        public void RegisterCapability<TCapability>(TCapability capability) where TCapability : class, IPluginCapability
            => Capabilities.Add(capability);
    }

    private sealed class FakeHostServices : IPluginHostServices
    {
        public FakeConfigQuery Configs { get; } = new();
        public FakeBackupRequests Backups { get; } = new();
        public FakeRestoreRequests Restores { get; } = new();
        public FakeKnotLink KnotLink { get; } = new();
        IReadOnlyConfigQueryService IPluginHostServices.Configs => Configs;
        IBackupRequestService IPluginHostServices.Backups => Backups;
        IRestoreRequestService IPluginHostServices.Restores => Restores;
        public FakeHistory History { get; } = new();
        IHistoryQueryService IPluginHostServices.History => History;
        public IPluginNotificationService Notifications { get; } = new FakeNotifications();
        IKnotLinkHostService IPluginHostServices.KnotLink => KnotLink;
        public IPluginDataStore DataStore { get; } = new FakeDataStore();
        public IPluginTemporaryStorage TemporaryStorage { get; init; } = new FakeTemporaryStorage();
        public IPluginLogger Logger { get; } = new FakeLogger();
    }

    private sealed class FakeConfigQuery : IReadOnlyConfigQueryService
    {
        public List<string> FindRequests { get; } = new();
        public List<ConfigSnapshot> QueryResults { get; } = new();
        public ValueTask<ConfigSnapshot?> FindAsync(string configId, CancellationToken cancellationToken)
        {
            FindRequests.Add(configId);
            return ValueTask.FromResult<ConfigSnapshot?>(new ConfigSnapshot(
                configId,
                new ConfigRevision("fake"),
                Kind,
                "Minecraft",
                Array.Empty<FolderSnapshot>(),
                new Dictionary<StateOwnerId, ProviderStateSnapshot>()));
        }

        public ValueTask<IReadOnlyList<ConfigSnapshot>> QueryAsync(
            ConfigKindRef? kind,
            CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<ConfigSnapshot>>(QueryResults
                .Where(value => !kind.HasValue || value.Kind == kind.Value)
                .ToArray());
    }

    private sealed class FakeBackupRequests : IBackupRequestService
    {
        public List<(string ConfigId, Guid? FolderId, BackupRequestOptions Options)> Requests { get; } = new();
        public TaskCompletionSource<bool> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OperationOutcome NextOutcome { get; set; } = OperationOutcome.Success;
        public ValueTask<OperationOutcome> RequestAsync(string configId, Guid? folderId, CancellationToken cancellationToken)
            => RequestAsync(configId, folderId, BackupRequestOptions.Default, cancellationToken);

        public ValueTask<OperationOutcome> RequestAsync(
            string configId,
            Guid? folderId,
            BackupRequestOptions options,
            CancellationToken cancellationToken)
        {
            Requests.Add((configId, folderId, options));
            Requested.TrySetResult(true);
            return ValueTask.FromResult(NextOutcome);
        }
    }

    private sealed class FakeRestoreRequests : IRestoreRequestService
    {
        public List<(string ConfigId, Guid FolderId, string HistoryId)> Requests { get; } = new();
        public List<(string ConfigId, Guid FolderId)> QuickRequests { get; } = new();
        public TaskCompletionSource<bool> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<OperationOutcome> RequestQuickAsync(string configId, Guid folderId, CancellationToken cancellationToken)
        {
            QuickRequests.Add((configId, folderId));
            Requested.TrySetResult(true);
            return ValueTask.FromResult(OperationOutcome.Success);
        }

        public ValueTask<OperationOutcome> RequestAsync(string configId, Guid folderId, string historyItemId, CancellationToken cancellationToken)
        {
            Requests.Add((configId, folderId, historyItemId));
            Requested.TrySetResult(true);
            return ValueTask.FromResult(OperationOutcome.Success);
        }
    }

    private sealed class FakeKnotLink : IKnotLinkHostService
    {
        public bool IsAvailable { get; set; } = true;
        public Func<string, IReadOnlyDictionary<string, string>, CancellationToken, Task>? OnSendAsync { get; set; }
        public List<(string Name, IReadOnlyDictionary<string, string> Arguments, DateTimeOffset SentAt)> Events { get; } = new();
        public async ValueTask SendAsync(string eventName, IReadOnlyDictionary<string, string> arguments, CancellationToken cancellationToken)
        {
            Events.Add((eventName, arguments, DateTimeOffset.UtcNow));
            if (OnSendAsync is not null)
            {
                await OnSendAsync(eventName, arguments, cancellationToken);
            }
        }
    }

    private sealed class FakeHistory : IHistoryQueryService
    {
        public List<HistoryVersionSnapshot> Items { get; } = new();
        public int QueryCount { get; private set; }
        public ValueTask<IReadOnlyList<HistoryVersionSnapshot>> QueryAsync(string configId, Guid? folderId, CancellationToken cancellationToken)
        {
            QueryCount++;
            return ValueTask.FromResult<IReadOnlyList<HistoryVersionSnapshot>>(Items
                    .Where(value => !folderId.HasValue || value.SourceId == folderId)
                    .ToArray());
        }
    }

    private sealed class FakeNotifications : IPluginNotificationService
    {
        public ValueTask ShowAsync(string title, string message, DiagnosticSeverity severity, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeDataStore : IPluginDataStore
    {
        public ValueTask<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken)
            => ValueTask.FromResult<Stream>(new MemoryStream());
        public ValueTask<Stream> OpenWriteAsync(string relativePath, CancellationToken cancellationToken)
            => ValueTask.FromResult<Stream>(new MemoryStream());
    }

    private sealed class FakeTemporaryStorage : IPluginTemporaryStorage
    {
        public ValueTask<string> CreateDirectoryAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(Path.GetTempPath());
    }

    private sealed class FakeLogger : IPluginLogger
    {
        public void Log(DiagnosticSeverity severity, string message, Exception? exception = null) { }
    }

    private sealed class TemporaryWorld : IDisposable
    {
        private TemporaryWorld(string root, string worldPath)
        {
            Root = root;
            WorldPath = worldPath;
        }

        public string Root { get; }
        public string WorldPath { get; }

        public static TemporaryWorld Create()
        {
            var root = Path.Combine(Path.GetTempPath(), "MineRewind.V3.Tests", Guid.NewGuid().ToString("N"));
            var world = Path.Combine(root, ".minecraft", "saves", "World");
            Directory.CreateDirectory(world);
            File.WriteAllText(Path.Combine(world, "level.dat"), "fixture");
            return new TemporaryWorld(root, Path.GetFullPath(world));
        }

        public FileStream AcquireSessionLock()
        {
            var path = Path.Combine(WorldPath, "session.lock");
            File.WriteAllBytes(path, [0]);
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
