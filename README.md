# MineRewind - Minecraft 存档增强插件

MineRewind 为 [FolderRewind](https://github.com/Leafuke/FolderRewind) 提供 Minecraft 存档发现、热备份、热还原、区域备份、地图预览和世界合并。Java 版支持热备份与热还原。Bedrock 版通过普通目录流程备份与还原，操作前请关闭游戏。

## 安装和使用

在 FolderRewind 的插件管理中启用 MineRewind。手动安装时，从 [GitHub Releases](https://github.com/Leafuke/FolderRewind-Plugin-Minecraft/releases) 下载 `.frplugin`，核对同版的 SHA-256，再使用「本地安装」导入。

- [Minecraft 快速入门](https://folderrewind.top/docs/guides/minecraft/quick-start)
- [热备份](https://folderrewind.top/docs/guides/minecraft/hot-backup)与[热还原](https://folderrewind.top/docs/guides/minecraft/hot-restore)
- [区域备份](https://folderrewind.top/docs/guides/minecraft/selected-region-backup)、[地图预览](https://folderrewind.top/docs/guides/minecraft/world-preview)与[世界合并](https://folderrewind.top/docs/guides/minecraft/world-merge)

## 构建

在插件仓库根目录使用 `global.json` 固定的 .NET 10 SDK 和 PowerShell 7。

```powershell
./tools/Build-Plugin.ps1
```

脚本还原依赖、编译、运行两套测试并打包。`.frplugin` 和 `.sha256` 输出到 `artifacts/packages/`，日志和 TRX 写入 `artifacts/test-results/`。

当前源码版本为 **1.11.3**，要求 **Plugin API 3.25 / Abstractions 3.25.0**。SDK 来源和候选构建见[契约说明](contracts/README.md)，布局和存档格式见[工程规范](docs/README.md)，发布步骤见[维护者发布指南](https://folderrewind.top/docs/architecture/releasing)。
