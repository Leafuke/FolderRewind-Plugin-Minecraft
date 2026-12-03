using System.Collections.ObjectModel;

namespace MineRewind.World;

public enum WorldLayoutFamily { Legacy, Namespaced }
public sealed record WorldLayoutIssue(string Code, string RelativePath, string? DimensionId = null);
public sealed record WorldRegionFile(ChunkComponentKind Component, RegionKey Region, string RelativePath);
public sealed record DimensionLayoutFacts(string Id, string RelativeRoot, WorldLayoutFamily Family,
    IReadOnlyDictionary<ChunkComponentKind, string> ComponentDirectories, IReadOnlyList<WorldRegionFile> RegionFiles);
/// <summary>Root resolution deliberately contains no file inventory or claims about region availability.</summary>
public sealed record DimensionRootFacts(string Id, string RelativeRoot, WorldLayoutFamily Family,
    IReadOnlyDictionary<ChunkComponentKind, string> ComponentDirectories);
public sealed record DimensionRootsFacts(string WorldId, IReadOnlyList<DimensionRootFacts> Dimensions,
    IReadOnlyList<WorldLayoutIssue> Issues);
/// <summary>All paths and identities are Source-relative, whether observed on disk or from a fixed inventory.</summary>
public sealed record WorldLayoutFacts(string WorldId, IReadOnlyList<DimensionLayoutFacts> Dimensions,
    IReadOnlyList<WorldLayoutIssue> Issues, bool IsComplete)
{
    public WorldIdentityEvidence IdentityEvidence { get; init; }
}

/// <summary>Bounded layout facts. Callers retain their distinct complete/partial/scope acceptance policy.</summary>
public static class WorldLayoutReader
{
    internal static WorldLayoutFamily BuiltInFamily(int dataVersion)
        => dataVersion >= 4786 ? WorldLayoutFamily.Namespaced : WorldLayoutFamily.Legacy;

    /// <summary>Resolve only the requested identities. No component contents or unrelated dimensions are traversed.</summary>
    public static DimensionRootsFacts ResolveDimensionRoots(string sourceRoot, string worldRoot,
        IReadOnlyCollection<string> dimensionIds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (dimensionIds.Count is < 1 or > 128) throw new InvalidDataException("Dimension selection budget exceeded.");
        var ids = dimensionIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Validate every identity before accessing the filesystem, including a later invalid selection.
        foreach (var id in ids) _ = NamespacedPath(id);
        (sourceRoot, worldRoot) = BindRoots(sourceRoot, worldRoot);
        var roots = new List<DimensionRootFacts>(); var issues = new List<WorldLayoutIssue>();
        foreach (var id in ids)
        {
            foreach (var (path, family) in DimensionCandidates(worldRoot, id))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(sourceRoot, path).Replace('\\', '/');
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                {
                    if (Directory.Exists(path)) issues.Add(new("dimension_outside_source", relative, id));
                    continue;
                }
                if (!IsDirectory(path)) continue;
                WorldPaths.RequireContained(sourceRoot, path);
                var components = new Dictionary<ChunkComponentKind, string>();
                for (var index = 0; index < MinecraftPathGrammar.Components.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var directory = Path.Combine(path, MinecraftPathGrammar.Components[index]);
                    if (!IsDirectory(directory)) continue;
                    WorldPaths.RequireContained(sourceRoot, directory);
                    components.Add((ChunkComponentKind)index, Path.GetRelativePath(sourceRoot, directory).Replace('\\', '/'));
                }
                if (!roots.Any(root => root.Id == id && root.RelativeRoot.Equals(relative, StringComparison.OrdinalIgnoreCase)))
                    roots.Add(new(id, relative, family, new ReadOnlyDictionary<ChunkComponentKind, string>(components)));
            }
        }
        foreach (var group in roots.GroupBy(root => root.Id, StringComparer.Ordinal).Where(group => group.Count() > 1))
            issues.Add(new("dimension_layout_ambiguous", Path.GetRelativePath(sourceRoot, worldRoot).Replace('\\', '/'), group.Key));
        return new(Path.GetRelativePath(sourceRoot, worldRoot).Replace('\\', '/'), roots.AsReadOnly(), issues.AsReadOnly());
    }

    public static WorldLayoutFacts Read(string sourceRoot, string worldRoot, bool rejectLinks = true, CancellationToken token = default)
        => Read(sourceRoot, worldRoot, rejectLinks, new WorldScanBudget(), token);

    internal static WorldLayoutFacts Read(string sourceRoot, string worldRoot, bool rejectLinks, WorldScanBudget budget, CancellationToken token)
    {
        (sourceRoot, worldRoot) = BindRoots(sourceRoot, worldRoot);
        var candidates = new Dictionary<(string Id, string Path), WorldLayoutFamily>();
        var issues = new List<WorldLayoutIssue>();
        foreach (var id in new[] { MinecraftPathGrammar.Overworld, MinecraftPathGrammar.Nether, MinecraftPathGrammar.End })
            foreach (var (path, family) in DimensionCandidates(worldRoot, id))
                if (family == WorldLayoutFamily.Legacy) Add(id, path, family);
        var dimensions = Path.Combine(worldRoot, "dimensions");
        if (Directory.Exists(dimensions))
        {
            foreach (var ns in Entries(dimensions).Where(Directory.Exists))
            {
                var pending = new Stack<(string Path, int Depth)>(); pending.Push((ns, 0));
                while (pending.TryPop(out var item))
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Depth > 16) throw new WorldScanLimitException("Dimension layout exceeds the depth limit.");
                    if (item.Depth > 0 && (HasComponents(item.Path) || Path.GetFileName(ns) == "minecraft"
                        && Path.GetFileName(item.Path) is "overworld" or "the_nether" or "the_end"))
                        Add(Path.GetFileName(ns) + ":" + Path.GetRelativePath(ns, item.Path).Replace('\\', '/'), item.Path, WorldLayoutFamily.Namespaced);
                    foreach (var child in Entries(item.Path, item.Depth + 1).Where(Directory.Exists))
                    {
                        if (Path.GetFileName(child) is "region" or "entities" or "poi" or "data") continue;
                        if (item.Depth + 1 > 16) throw new WorldScanLimitException("Dimension layout exceeds the depth limit.");
                        pending.Push((child, item.Depth + 1));
                    }
                }
            }
        }
        var result = new List<DimensionLayoutFacts>();
        foreach (var (candidate, family) in candidates.OrderBy(p => p.Key.Id, StringComparer.Ordinal).ThenBy(p => p.Key.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var components = new Dictionary<ChunkComponentKind, string>(); var files = new List<WorldRegionFile>();
            for (var index = 0; index < MinecraftPathGrammar.Components.Count; index++)
            {
                var component = (ChunkComponentKind)index;
                var directory = Path.Combine(candidate.Path, MinecraftPathGrammar.Components[index]);
                if (!Directory.Exists(directory)) continue;
                try { WorldPaths.RequireContained(sourceRoot, directory); }
                catch (IOException) when (!rejectLinks) { budget.MarkIncomplete(); issues.Add(new("linked_component", Relative(directory), candidate.Id)); continue; }
                components.Add(component, Relative(directory));
                foreach (var file in Entries(directory))
                    if (!Directory.Exists(file) && MinecraftPathGrammar.TryRegionName(file, out var region)) files.Add(new(component, region, Relative(file)));
            }
            result.Add(new(candidate.Id, Relative(candidate.Path), family,
                new ReadOnlyDictionary<ChunkComponentKind, string>(components), files.AsReadOnly()));
        }
        foreach (var duplicate in result.GroupBy(d => d.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
            issues.Add(new("dimension_layout_ambiguous", Relative(worldRoot), duplicate.Key));
        if (budget.Incomplete) issues.Add(new("layout_read_incomplete", Relative(worldRoot)));
        var evidence = (File.Exists(Path.Combine(worldRoot, "level.dat")) ? WorldIdentityEvidence.PrimaryMetadata : 0)
            | (File.Exists(Path.Combine(worldRoot, "level.dat_old")) ? WorldIdentityEvidence.BackupMetadata : 0)
            | (File.Exists(Path.Combine(worldRoot, "session.lock")) ? WorldIdentityEvidence.SessionLock : 0)
            | (result.Any(d => d.ComponentDirectories.Count != 0) ? WorldIdentityEvidence.WorldLayout : 0);
        return new(Relative(worldRoot), result.AsReadOnly(), issues.AsReadOnly(), !budget.Incomplete) { IdentityEvidence = evidence };

        string Relative(string path) => Path.GetRelativePath(sourceRoot, path).Replace('\\', '/');
        IEnumerable<string> Entries(string directory, int depth = 0)
        {
            using var iterator = budget.Entries(sourceRoot, directory, token, rejectLinks, depth).GetEnumerator();
            while (true)
            {
                bool next;
                try { next = iterator.MoveNext(); }
                catch (WorldScanLimitException) when (!rejectLinks) { yield break; }
                if (!next) yield break;
                yield return iterator.Current;
            }
        }
        void Add(string id, string path, WorldLayoutFamily family)
        {
            if (!Directory.Exists(path)) return;
            var relative = Relative(path);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
            { issues.Add(new("dimension_outside_source", relative, id)); return; }
            try { path = WorldPaths.RequireContained(sourceRoot, path); }
            catch (IOException) when (!rejectLinks) { budget.MarkIncomplete(); issues.Add(new("linked_dimension", relative, id)); return; }
            if (!candidates.Keys.Any(key => key.Id == id && key.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) candidates.Add((id, path), family);
        }
    }

    private static (string Source, string World) BindRoots(string sourceRoot, string worldRoot)
    {
        sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        // Resolve only an explicit Source alias. Discovered child links never grant authority.
        if ((File.GetAttributes(sourceRoot) & FileAttributes.ReparsePoint) != 0)
        {
            var relativeWorld = Path.GetRelativePath(sourceRoot, Path.GetFullPath(worldRoot));
            if (Path.IsPathRooted(relativeWorld) || relativeWorld == ".." || relativeWorld.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("World path is outside the configured source.");
            sourceRoot = new DirectoryInfo(sourceRoot).ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? throw new IOException("Configured Source alias cannot be resolved.");
            worldRoot = Path.GetFullPath(Path.Combine(sourceRoot, relativeWorld));
        }
        return (sourceRoot, WorldPaths.RequireContained(sourceRoot, worldRoot));
    }

    private static IEnumerable<(string Path, WorldLayoutFamily Family)> DimensionCandidates(string world, string id)
    {
        var namespaced = Path.Combine(world, NamespacedPath(id).Replace('/', Path.DirectorySeparatorChar));
        if (id == MinecraftPathGrammar.Overworld)
        {
            if (HasComponents(world) || !Directory.Exists(namespaced)) yield return (world, WorldLayoutFamily.Legacy);
        }
        else if (id is MinecraftPathGrammar.Nether or MinecraftPathGrammar.End)
        {
            var nether = id == MinecraftPathGrammar.Nether;
            var child = nether ? "DIM-1" : "DIM1";
            yield return (Path.Combine(world, child), WorldLayoutFamily.Legacy);
            if (Path.GetDirectoryName(world) is { } parent)
                yield return (Path.Combine(parent, Path.GetFileName(world) + (nether ? "_nether" : "_the_end"), child), WorldLayoutFamily.Legacy);
        }
        yield return (namespaced, WorldLayoutFamily.Namespaced);
    }

    private static string NamespacedPath(string id)
    {
        var separator = id?.IndexOf(':') ?? -1;
        if (separator <= 0 || separator == id!.Length - 1)
            throw new InvalidDataException("Invalid dimension identity.");
        var relative = Semantic.SemanticPaths.Normalize("dimensions/" + id[..separator] + "/" + id[(separator + 1)..]);
        if (!MinecraftPathGrammar.TryDimension(relative, out var parsed, out _) || parsed != id)
            throw new InvalidDataException("Invalid dimension identity.");
        return relative;
    }

    private static bool IsDirectory(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public static IReadOnlyList<WorldLayoutFacts> FromInventory(IEnumerable<string> relativePaths)
    {
        var paths = new List<string>(); long characters = 0;
        foreach (var path in relativePaths)
        {
            if (paths.Count == Semantic.SemanticPaths.MaximumInventoryEntries
                || (characters += path.Length) > Semantic.SemanticPaths.MaximumInventoryPathCharacters)
                throw new IOException("Fixed layout inventory exceeds its metadata budget.");
            paths.Add(Semantic.SemanticPaths.Normalize(path));
        }
        var worlds = MinecraftPathGrammar.WorldRoots(paths);
        var addressed = paths.Select(path => (Path: path, Address: MinecraftPathGrammar.TryRegionAddress(path, worlds, out var address) ? address : null))
            .Where(item => item.Address is not null).ToArray();
        return addressed.GroupBy(item => item.Address!.WorldId, StringComparer.Ordinal).Select(world =>
        {
            var dimensions = world.GroupBy(item => (item.Address!.DimensionId, Root: Parent(Parent(item.Path)))).Select(group =>
            {
                var components = group.GroupBy(item => item.Address!.Component).ToDictionary(g => g.Key, g => Parent(g.First().Path));
                var relative = group.Key.Root;
                var local = world.Key == "." ? relative : relative == world.Key ? "" : relative[(world.Key.Length + 1)..];
                MinecraftPathGrammar.TryDimension(local, out _, out var family);
                return new DimensionLayoutFacts(group.Key.DimensionId, relative.Length == 0 ? "." : relative, family,
                    new ReadOnlyDictionary<ChunkComponentKind, string>(components), Array.AsReadOnly(group.Select(item =>
                        new WorldRegionFile(item.Address!.Component, new(item.Address.X, item.Address.Z), item.Path)).ToArray()));
            }).ToArray();
            var issues = dimensions.GroupBy(d => d.Id, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => new WorldLayoutIssue("dimension_layout_ambiguous", world.Key, g.Key)).ToArray();
            var prefix = world.Key == "." ? "" : world.Key + "/";
            return new WorldLayoutFacts(world.Key, Array.AsReadOnly(dimensions), Array.AsReadOnly(issues), true)
            {
                IdentityEvidence = WorldIdentityEvidence.WorldLayout
                    | (paths.Contains(prefix + "level.dat", StringComparer.Ordinal) ? WorldIdentityEvidence.PrimaryMetadata : 0)
                    | (paths.Contains(prefix + "level.dat_old", StringComparer.Ordinal) ? WorldIdentityEvidence.BackupMetadata : 0)
                    | (paths.Contains(prefix + "session.lock", StringComparer.Ordinal) ? WorldIdentityEvidence.SessionLock : 0)
            };
        }).OrderBy(w => w.WorldId, StringComparer.Ordinal).ToArray();
        static string Parent(string path) => path.LastIndexOf('/') is var slash && slash >= 0 ? path[..slash] : "";
    }

    private static bool HasComponents(string path) => MinecraftPathGrammar.Components.Any(component => Directory.Exists(Path.Combine(path, component)));
}
