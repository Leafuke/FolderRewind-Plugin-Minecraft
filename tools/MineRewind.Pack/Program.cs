using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static MineRewind.Pack.ProductIdentity;

if (args.Length != 6 || args[2] != "--sdk-version" || args[4] != "--allow-development" || args[5] is not ("true" or "false"))
{
    Console.Error.WriteLine("Usage: MineRewind.Pack <staging> <output.frplugin> --sdk-version <version> --allow-development <true|false>");
    return 2;
}

var source = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
var manifestPath = Path.Combine(source, "manifest.json");
using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
var root = manifest.RootElement;
if (root.GetProperty("manifestVersion").GetInt32() != 3)
    throw new InvalidDataException("Only v3 manifests can be packed.");
var entryAssembly = root.GetProperty("entryAssembly").GetString()
    ?? throw new InvalidDataException("entryAssembly is required.");
var settingsSchema = root.GetProperty("settingsSchema").GetString()
    ?? throw new InvalidDataException("settingsSchema is required.");
if (entryAssembly != "MineRewind.dll" || settingsSchema != "settings.schema.json") throw new InvalidDataException("Unexpected entry or settings path.");
foreach (var required in new[] { entryAssembly, settingsSchema })
{
    if (!File.Exists(Path.Combine(source, required)))
        throw new InvalidDataException($"Required payload '{required}' is missing.");
}

var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{ "MineRewind.dll", "MineRewind.World.dll", "fNbt.dll", "K4os.Compression.LZ4.dll", "System.IO.Hashing.dll", "preview-dependencies.NOTICE.txt", "manifest.json", "settings.schema.json", "contract-source.json" };
var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).OrderBy(value => value, StringComparer.Ordinal).ToArray();
if (files.Length != allowed.Count || !files.All(file => allowed.Contains(Path.GetRelativePath(source, file))))
    throw new InvalidDataException("Package staging inventory differs from the approved payload; use a clean staging directory.");
ValidatePackage(source, root, args[3], args[5] == "true");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
try
{
    using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
    {
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var target = entry.Open();
            using var input = File.OpenRead(file);
            input.CopyTo(target);
        }
    }
    File.Move(temporary, output, overwrite: true);
}
finally
{
    if (File.Exists(temporary)) File.Delete(temporary);
}

await using var package = File.OpenRead(output);
var hash = Convert.ToHexString(await SHA256.HashDataAsync(package)).ToLowerInvariant();
await File.WriteAllTextAsync(output + ".sha256", hash + "  " + Path.GetFileName(output) + Environment.NewLine);
Console.WriteLine($"{output}\nSHA256={hash}");
return 0;

static void ValidatePackage(string source, JsonElement manifest, string sdkVersion, bool allowDevelopment)
{
    var product = manifest.GetProperty("version").GetString() ?? throw new InvalidDataException("Missing product version.");
    var numeric = NumericVersion(product);
    var entry = Path.Combine(source, "MineRewind.dll");
    var assembly = AssemblyName.GetAssemblyName(entry);
    var info = FileVersionInfo.GetVersionInfo(entry);
    if (assembly.Name != "MineRewind" || assembly.Version != numeric || info.FileVersion != numeric.ToString()
        || !ProductMatches(info.ProductVersion, product)) throw new InvalidDataException("Entry assembly version differs from Manifest product identity.");
    using (var input = File.OpenRead(entry))
    using (var pe = new PEReader(input))
    {
        var architectures = manifest.GetProperty("architectures").EnumerateArray().Select(a => a.GetString()).ToArray();
        if (architectures.Length != 1 || architectures[0] != "any" || pe.PEHeaders.CoffHeader.Machine != Machine.I386
            || pe.PEHeaders.CorHeader is not { } cor || (cor.Flags & CorFlags.ILOnly) == 0
            || (cor.Flags & (CorFlags.Requires32Bit | CorFlags.Prefers32Bit)) != 0)
            throw new InvalidDataException("The entry assembly must satisfy the declared portable architecture.");
        var metadata = pe.GetMetadataReader();
        var entryType = manifest.GetProperty("entryType").GetString();
        if (!metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Any(t =>
            metadata.GetString(t.Namespace) + "." + metadata.GetString(t.Name) == entryType)) throw new InvalidDataException("Entry type is missing.");
        if (!metadata.AssemblyReferences.Select(metadata.GetAssemblyReference).Any(a =>
            metadata.GetString(a.Name) == "FolderRewind.Plugin.Abstractions" && a.Version == new Version(3, 0, 0, 0)))
            throw new InvalidDataException("Entry SDK assembly identity differs.");
    }
    using var provenance = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "contract-source.json")));
    var contract = provenance.RootElement;
    var api = manifest.GetProperty("pluginApi");
    var apiVersion = $"{api.GetProperty("major").GetInt32()}.{api.GetProperty("minor").GetInt32()}";
    if (sdkVersion != apiVersion + ".0" || contract.GetProperty("version").GetString() != sdkVersion
        || contract.GetProperty("apiVersion").GetString() != apiVersion)
        throw new InvalidDataException("SDK version, Manifest API and SDK provenance must agree.");
    var sourceState = allowDevelopment ? "development-candidate" : "committed";
    if (contract.GetProperty("sourceState").GetString() != sourceState)
        throw new InvalidDataException("SDK provenance does not match the selected build mode.");
    using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "settings.schema.json")));
}
