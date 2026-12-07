using FolderRewind.Plugin.Abstractions;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin : ICorrelatedTargetMatcher
{
    public async ValueTask<CorrelatedTargetMatches> MatchAsync(string physicalRoot, PluginInvocationContext context)
    {
        EnsureActivated();
        var configs = await context.HostServices.Configs.QueryAsync(MinecraftKind, context.OperationCancellation)
            .ConfigureAwait(false);
        return await Task.Run(() => MatchPhysicalWorld(physicalRoot, configs, context.OperationCancellation),
            context.OperationCancellation).ConfigureAwait(false);
    }

    private static CorrelatedTargetMatches MatchPhysicalWorld(string requestedPath, IReadOnlyList<ConfigSnapshot> configs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string requestedRoot;
        try
        {
            requestedRoot = PhysicalWorldDirectory.Resolve(requestedPath);
            var metadata = File.GetAttributes(Path.Combine(requestedRoot, "level.dat"));
            if ((metadata & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return new(false, []);
        }
        catch (Exception error) when (IsPathUnavailable(error))
        {
            return new(false, []);
        }

        var targets = new List<CorrelatedTargetMatch>();
        foreach (var config in configs.Where(config => config.Kind == MinecraftKind))
        foreach (var folder in config.Folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var source = PhysicalWorldDirectory.Resolve(folder.Path);
                var direct = string.Equals(source, requestedRoot, StringComparison.Ordinal);
                if (direct || ContainsWorld(source, requestedRoot, cancellationToken))
                    targets.Add(new(config.ConfigId, folder.FolderId, requestedRoot, !direct));
            }
            catch (Exception error) when (IsPathUnavailable(error))
            {
                // An unavailable source cannot contribute a match for this world.
            }
        }
        return new(true, targets);
    }

    private static bool ContainsWorld(string source, string world, CancellationToken token)
    {
        var relative = Path.GetRelativePath(source, world);
        if (Path.IsPathRooted(relative) || relative is "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var path = source;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar))
        {
            token.ThrowIfCancellationRequested();
            path = Path.Combine(path, component);
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
        }
        // Verify the endpoint using physical paths on filesystems with case-sensitive directories.
        return string.Equals(PhysicalWorldDirectory.Resolve(path), world, StringComparison.Ordinal);
    }

    private static bool IsPathUnavailable(Exception error)
        => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
