# MineRewind - Minecraft 存档增强插件

MineRewind 是 [FolderRewind](https://github.com/Leafuke/FolderRewind) 的 Minecraft 插件，可以发现存档、协调游戏内备份与还原，并提供 Java 世界的地图和合并工具。

## 功能

- **存档发现**：扫描常见启动器和游戏目录，选择 Java 或 Bedrock 世界并创建备份项目。也可以手动指定存档目录。
- **游戏内备份与还原**：Java 世界可以通过 KnotLink 和兼容的游戏侧组件协调保存、备份及还原。普通还原时可以选择保留玩家的位置、背包和经验等状态。
- **地图与区域备份**：浏览 Java 世界的地形和历史版本，比较两个世界，并为每个世界选择备份区域。选区会扩展到相交的区域文件边界。
- **世界合并**：在分支合并中按世界或区块处理 Java 存档的变更。实验性地形合并工具可以将独立存档的主世界区块写入新世界。操作前须退出两个世界，并确认两侧存档使用相同的受支持数据版本和兼容的世界布局。
- **实验性增量存储**：Java 世界可以启用无损增量备份，复用未变内容。恢复这类备份时需要兼容的 MineRewind 插件及完整的备份依赖。

Bedrock 世界使用普通文件夹备份与还原，请在操作前关闭游戏。地图、区域备份、玩家状态保留和世界合并面向 Java 世界。

## 安装和使用

FolderRewind 自带 MineRewind，可以在「设置」的插件管理中启用。

需要手动安装时，从 [GitHub Releases](https://github.com/Leafuke/FolderRewind-Plugin-Minecraft/releases) 下载 `.frplugin` 和同版 `.sha256` 文件，核对 SHA-256 后在插件管理中选择「安装 .frplugin 插件包」。

在 FolderRewind 首页选择「新建备份项目 → Minecraft」，发现或手动选择世界，并把备份存放在存档目录之外。游戏运行时执行备份或还原，需要先准备 KnotLink 与游戏侧组件；热还原会协调游戏保存和退出，再恢复文件。

- [Minecraft 快速开始](https://folderrewind.top/docs/guides/minecraft/quick-start)
- [热备份](https://folderrewind.top/docs/guides/minecraft/hot-backup)与[热还原和玩家保留](https://folderrewind.top/docs/guides/minecraft/hot-restore)
- [区域备份](https://folderrewind.top/docs/guides/minecraft/selected-region-backup)、[地图预览](https://folderrewind.top/docs/guides/minecraft/world-preview)与[世界合并](https://folderrewind.top/docs/guides/minecraft/world-merge)

## 构建

在插件仓库根目录使用 [global.json](global.json) 指定的 .NET 10 SDK 和 PowerShell 7：

```powershell
./tools/Build-Plugin.ps1
```

脚本还原依赖、编译、运行两套测试并打包。`.frplugin` 和 `.sha256` 输出到 `artifacts/packages/`，日志和 TRX 写入 `artifacts/test-results/`。当前源码使用 `FolderRewind.Plugin.Abstractions` 3.25.0；SDK 来源和候选构建见[契约说明](contracts/README.md)，布局和存档格式见[工程规范](docs/README.md)，发布步骤见[维护者发布指南](https://folderrewind.top/docs/architecture/releasing)。

## 许可

许可条款见 [LICENSE](LICENSE.txt)。
