using FolderRewind.Plugin.Abstractions;

namespace MineRewind.Tests;

public sealed partial class SemanticMergeTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ZeroByteBranchesRequireOneExplicitChoicePerCoordinate(bool bothEmpty)
    {
        const string terrain = "region/r.0.0.mca";
        const string poi = "poi/r.0.0.mca";
        var ancestor = World((terrain, Region((0, Nbt(0, 0, 1)), (1, Nbt(1, 0, 1)))), (poi, Region((0, Nbt(0, 0, 1)))));
        var target = bothEmpty ? World((terrain, []), (poi, [])) : World((terrain, Region((0, Nbt(0, 0, 2)))), (poi, ancestor[poi]));
        var source = World((terrain, []), (poi, []));
        var run = await Analyze(ancestor, target, source);
        var subject = run.Plan.Subjects.Single();
        Assert.IsFalse(subject.IsAutomatic);
        CollectionAssert.AreEquivalent(new[] { MergeDecisionKind.Base, MergeDecisionKind.Ours, MergeDecisionKind.Theirs }, subject.AllowedDecisions.ToArray());
        Assert.Contains(terrain, subject.Description.Default);
        Assert.Contains(poi, subject.Description.Default);
        Assert.AreEqual(new SpatialPreviewBounds(0, 0, 512, 512), subject.SpatialLocations.Single().Bounds);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => run.Build(MergeDecisionKind.Automatic));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => run.Build(MergeDecisionKind.Delete));

        var keepBase = await run.Build(MergeDecisionKind.Base);
        CollectionAssert.AreEqual(ancestor[terrain], keepBase[terrain]);
        CollectionAssert.AreEqual(ancestor[poi], keepBase[poi]);
        var keepTarget = await run.Build(MergeDecisionKind.Ours);
        CollectionAssert.AreEqual(target[terrain], keepTarget[terrain]);
        CollectionAssert.AreEqual(target[poi], keepTarget[poi]);
        var keepSource = await run.Build(MergeDecisionKind.Theirs);
        Assert.IsEmpty(keepSource[terrain]);
        Assert.IsEmpty(keepSource[poi]);
    }

    [TestMethod]
    public async Task EntityClearanceRequiresExistingWholeWorldChoice()
    {
        const string terrain = "region/r.0.0.mca";
        const string entities = "entities/r.0.0.mca";
        var ancestor = World((terrain, Region((0, Nbt(0, 0, 1)))), (entities, Region((0, Nbt(0, 0, 1)))));
        var source = World((terrain, Region((0, Nbt(0, 0, 2)))), (entities, []));
        var conservative = await Analyze(ancestor, ancestor, source);
        Assert.IsTrue(conservative.Plan.Groups.Single().State.GetProperty("WholeWorld").GetBoolean());
        Assert.IsFalse(conservative.Plan.Subjects.Single().IsAutomatic);
        Assert.IsEmpty((await conservative.Build(MergeDecisionKind.Theirs))[entities]);

        var terrainFirst = await Analyze(ancestor, ancestor, source, "terrain-first");
        Assert.IsTrue(terrainFirst.Plan.Subjects.Single().IsAutomatic);
        var composed = await terrainFirst.Build();
        CollectionAssert.AreEqual(ancestor[entities], composed[entities]);
        CollectionAssert.AreEqual(source[terrain], composed[terrain]);
    }

    [TestMethod]
    public async Task TerrainFirstRegionChoiceKeepsPinnedTerrainPoiAndEntities()
    {
        const string terrain = "region/r.0.0.mca";
        const string poi = "poi/r.0.0.mca";
        const string entities = "entities/r.0.0.mca";
        var embedded = TerrainNbt(0, 0, 2, "populated");
        var ancestor = World((terrain, Region((0, embedded), (1, Nbt(1, 0, 1)))),
            (poi, Region((0, Nbt(0, 0, 1)), (1, Nbt(1, 0, 1)))), (entities, Region((0, Nbt(0, 0, 1)))));
        var source = World((terrain, []), (poi, []), (entities, []));
        var run = await Analyze(ancestor, ancestor, source, "terrain-first");
        Assert.IsFalse(run.Plan.Subjects.Single().IsAutomatic);
        Assert.AreEqual(OperationOutcome.SuccessWithWarnings, run.AnalysisResult.Outcome);
        var output = await run.Build(MergeDecisionKind.Theirs);
        CollectionAssert.AreEqual(Region((0, embedded)), output[terrain]);
        CollectionAssert.AreEqual(Region((0, Nbt(0, 0, 1))), output[poi]);
        CollectionAssert.AreEqual(ancestor[entities], output[entities]);
    }

    [TestMethod]
    public async Task EmptyPlaceholderWithoutAncestorChunksProducesNoConflict()
    {
        const string terrain = "region/r.0.0.mca";
        var ancestor = World((terrain, Region()));
        var source = World((terrain, []));
        var run = await Analyze(ancestor, source, source);
        Assert.IsEmpty(run.Plan.Subjects);
        Assert.IsEmpty((await run.Build())[terrain]);
    }
}
