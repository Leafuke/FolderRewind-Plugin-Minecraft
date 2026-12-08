# Public Host contract

MineRewind 1.11.1 targets the published `FolderRewind.Plugin.Abstractions 3.25.0` / Plugin API 3.25 with assembly identity `3.0.0.0`. `source-manifest.json` records the Host source commit, source digest, public package URL, package SHA-256 and contract DLL SHA-256. The source hashes cover the committed Git blobs so that checkout line endings do not affect them.

The release workflow restores the pinned SDK from NuGet.org into a dedicated package cache. `PackFrPlugin` verifies the restored NuGet archive, the DLL inside it and the DLL selected by MSBuild against the recorded hashes. After restore, `dotnet msbuild MineRewind/MineRewind.csproj -t:VerifyResolvedContract` runs the same check independently.

After testing and publishing a new API candidate, run Host `scripts/release/Export-PublishedPluginContract.ps1 -CandidatePackage <tested.nupkg> -PluginRoot <this-repository>` from the candidate's Host commit. It checks that the public and candidate DLLs match, keeps the download under the Host's `artifacts/` and updates the provenance and SDK version. Commit the SDK version and `source-manifest.json` changes.

Build and test both adapter and World suites using an empty cache and NuGet.org. The plugin has no Host project/source references. The frplugin carries `contract-source.json`, never the Abstractions DLL. Packaging uses isolated staging and rejects an inventory that differs from the approved payload.

See the [maintainer release workflow](https://folderrewind.top/en/docs/architecture/releasing) for candidate publication, public restore, plugin packaging and Host integration. Local preview exports are development inputs and do not establish a public SDK release.

For an isolated candidate build, run `tools/Build-Plugin.ps1 -Development` with the candidate's `-Provenance`, `-NuGetConfig` and an isolated `-PackageCache`. The build verifies the explicit candidate archive alongside the restored archive and the resolved DLL. Packaging checks the assembly and product versions, API, portable entry architecture and approved payload, including `contract-source.json` for the selected build mode.

The [read and incremental state specification](minecraft-read-and-state-v1.md) defines bounded NBT/scanning profiles, metadata cancellation, and optional diagnostic summaries for the existing v1 format. Preview providers implement the API 3.18 demand contract; no legacy preview invocation path is retained.

The [layout facts specification](../docs/architecture/world-layout-facts.md) defines shared path grammar, Source boundaries and purpose-specific recognition, including selected-dimension root resolution without file enumeration. The [Full v1 specification](../docs/architecture/minecraft-world-full-v1.md) defines legacy read-only compatibility, write retirement and materialization space lifetimes. The independent `global.json` pins .NET 10.0.404 with `latestPatch`. Use `tools/Build-Plugin.ps1` to restore, build, test and package the plugin locally or in CI.
