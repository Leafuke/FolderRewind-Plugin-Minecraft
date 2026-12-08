using FolderRewind.Plugin.Abstractions;
using MineRewind.World;
using MineRewind.World.Semantic;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin
{
    public async ValueTask<IReadOnlyList<CapturedFileFinding>> ValidateCapturedSourceAsync(
        CapturedSourceValidationRequest request, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        var candidates = request.RiskPaths.Where(path => MinecraftPathGrammar.TryRegionName(path, out _)).ToArray();
        if (candidates.Length == 0)
            return request.RiskPaths.Select(path => new CapturedFileFinding(path, CapturedFileStatus.NoKnownDefect)).ToArray();

        var worlds = MinecraftPathGrammar.WorldRoots(request.Source.LogicalPaths);
        var regions = new Dictionary<string, RegionAddress>(StringComparer.Ordinal);
        foreach (var path in candidates)
            if (MinecraftPathGrammar.TryRegionAddress(path, worlds, out var address)
                && (worlds.Length == 0 || worlds.Contains(address!.WorldId == "." ? "" : address.WorldId, StringComparer.Ordinal)))
                regions.Add(path, address!);

        var streams = await request.Source.OpenRiskFilesAsync(regions.Keys.ToArray(), token).ConfigureAwait(false);
        var findings = new List<CapturedFileFinding>(request.RiskPaths.Count);
        foreach (var path in request.RiskPaths)
        {
            token.ThrowIfCancellationRequested();
            if (!regions.TryGetValue(path, out var region))
            {
                findings.Add(new(path, CapturedFileStatus.NoKnownDefect));
                continue;
            }
            if (!streams.TryGetValue(path, out var stream))
            {
                findings.Add(new(path, CapturedFileStatus.Unknown));
                continue;
            }
            var state = await AnvilReader.CheckRegionStructureAsync(stream, path, region,
                external => request.Source.GetPathPresence(external) switch
                {
                    CapturedPathPresence.Present => true,
                    CapturedPathPresence.Missing => false,
                    _ => null
                }, token).ConfigureAwait(false);
            findings.Add(new(path, state switch
            {
                ChunkReadState.Present => CapturedFileStatus.NoKnownDefect,
                ChunkReadState.Corrupt => CapturedFileStatus.Invalid,
                _ => CapturedFileStatus.Unknown
            }));
        }
        return findings;
    }
}
