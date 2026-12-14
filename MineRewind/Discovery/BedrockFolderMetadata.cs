using FolderRewind.Plugin.Abstractions;

namespace MineRewind;

public sealed partial class MinecraftSavesPlugin
{
    private sealed class BedrockFolderMetadata : IFolderMetadataCapability
    {
        public ConfigKindRef Kind => BedrockKind;

        public ValueTask<FolderMetadataResult> ReadAsync(FolderMetadataRequest request, PluginInvocationContext context)
        {
            const string source = "bedrock";
            const string coverFile = "world_icon.jpeg";
            var root = Discovery.MinecraftDiscoveryContext.Normalize(request.Folder.Path);
            if (root is null)
                return ValueTask.FromResult(new FolderMetadataResult([], []));

            var scan = new Discovery.MinecraftDiscoveryContext(context.OperationCancellation);
            scan.RegisterRoot(root);
            var fields = new List<FolderMetadataField>();
            var name = Discovery.MinecraftLayoutScanner.ReadBedrockWorldName(scan, root, source);
            if (name is not null)
                fields.Add(Field("bedrock-world-name", "World name", "世界名称", name));

            var cover = Path.Combine(root, coverFile);
            if (!scan.SkipLinkedPath(cover, source) && File.Exists(cover))
                fields.Add(Field("bedrock-world-cover", "World cover", "世界封面", coverFile));

            return ValueTask.FromResult(new FolderMetadataResult(fields, scan.Diagnostics));
        }

        private static FolderMetadataField Field(string key, string english, string chinese, string value)
            => new(key, new(english, new Dictionary<string, string> { ["zh-CN"] = chinese }),
                new(value, new Dictionary<string, string>()));
    }
}
