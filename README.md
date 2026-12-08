# LyricBridge · 潮汐歌词

独立的 Windows 托盘歌词桥：读取系统媒体会话，匹配歌词，并通过本地 HTTP / WebSocket 服务提供播放状态和歌词。

启动程序后，壁纸自动连接本机歌词服务。控制网页可直接打开 `http://127.0.0.1:8765/`，也可从托盘的「网页预览测试」打开，无需密钥或配对。程序仅监听本机，保留 Host 和网页来源校验。

此目录可单独复制到其他位置或作为 GitHub 仓库根目录。只包含 LyricBridge，不包含壁纸场景、3D 模型、特效、Three.js、字体资产或 Node.js 工程。

## 说人话

此项目完全由AI编写 
针对Wallpaper engine独立网页壁纸歌词显示开发的软件
出现任何修复和和优化 可自行提交给AI处理 我单纯是负责底层逻辑

适配壁纸：
壁纸名：麻匪 CD光盘磁带四合一 媒体识别 4-in-1 CD optical disc tape Media Player
壁纸名链接：暂未发布 暂时留空

目前适配开源播放器推荐
- 澜音CeruMusic：https://github.com/timeshiftsauce/CeruMusic
- SPlayer：https://github.com/imsyy/SPlayer
- HyPlayer：https://github.com/HyPlayer/HyPlayer

### 歌词来源说明

- **自动检索（默认）**　同时查询网易云音乐、QQ音乐和 LRCLIB，根据歌名、歌手、专辑和时长尝试匹配歌词。双方专辑均有值时必须一致；歌手缺失时必须有相符的专辑和时长。
- **网易云音乐**　只查询网易云音乐。
- **QQ音乐**　只查询 QQ音乐。
- **LRCLIB**　只查询 LRCLIB 开放歌词库。

- **Spotify、Apple Music、汽水音乐、酷狗音乐**
这四个平台目前都无法在潮汐歌词里直接取词。Spotify 和 Apple Music 的公开接口不提供歌词正文，汽水音乐和酷狗音乐当前未接入为歌词来源。

用这些播放器听歌时，只要潮汐歌词能识别当前曲目，就可以选「自动检索」尝试匹配。歌曲未被识别时，可以打开「网页预览测试」，手动输入歌名和歌手搜索。

## 内容

- `*.cs`、`LyricBridge.csproj`：软件源码及 .NET 工程。
- `note.ico`：程序与托盘图标。
- `wwwroot/index.html`：软件自己的歌词控制页，包含歌词查看、搜索、导入和校准；编译时内嵌到 exe。这不是壁纸页面，不能删除。
- `build.cmd`、`build.ps1`：独立构建入口。
- `一键打包到根目录.cmd`：双击后将单文件程序生成在本目录根目录。
- `歌词桥网页预览.cmd`：启动本目录中的程序并打开歌词网页。
- `THIRD_PARTY_NOTICES.md`：软件依赖声明。

## 构建

开发环境需要 Windows 和支持本工程的 .NET 8 SDK，首次构建需要连接 NuGet 获取依赖。无需 npm、Node.js 或父目录里的任何工程文件。

双击 `build.cmd`，或在 PowerShell 中运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -RestartRunning
```

生成 `release/LyricBridge.exe`，Windows x64 自包含单文件版本。打包程序会先通过内置离线自检，再替换旧版本；仅当目标程序正在运行且自检通过后才会停止并重启它。失败时保留现有 EXE。

若希望 exe 直接放在本目录根目录，双击 `一键打包到根目录.cmd`。它会验证后更新单文件 `LyricBridge.exe`，并清理临时发布目录。

打包后双击 `歌词桥网页预览.cmd`，可启动托盘程序并打开本机歌词网页。

运行 `LyricBridge.exe`（或 `release/LyricBridge.exe`）后，右键托盘图标可选择歌词来源。自动检索查询网易云音乐、QQ音乐和 LRCLIB。选择单个平台时只查该平台，选择“仅本地歌词”时关闭在线检索。点击“歌词来源说明…”可查看 Spotify 和 Apple Music 的歌词接口限制。

选择“网页预览测试”访问控制页，默认地址为 `http://127.0.0.1:8765`，WebSocket 为 `ws://127.0.0.1:8765`。播放器功能取决于其媒体会话支持。“开机自动启动”可在托盘菜单中开启。

程序会在 exe 旁的 `data/` 写入日志、配置和歌词缓存，请放在可写目录中。单实例按端口识别；运行其他位置的旧版本时应先退出它，再测试本目录的 exe。

## 验证及发布

内置离线自检（根目录打包时）：

```powershell
Start-Process .\LyricBridge.exe -ArgumentList '--self-test' -Wait
Get-Content .\data\run.log
```

GitHub 源码仓库包含此目录的源码、控制页、脚本和说明；`.gitignore` 排除了构建产物和个人运行数据。二进制通过 GitHub Releases 发布，可打包 `release/` 中的 exe 与依赖声明，勿附带 `data/`、`lyrics/`、日志或个人缓存。控制页已内嵌，不要求在 exe 旁另外分发 `wwwroot/`。

此目录由原工程根目录的“歌词桥备份到EXE.cmd”更新。备份是复制源码，不是移动，也不执行编译。不要同时编辑两份源码；以原工程 `bridge/` 为源，修改后重新备份，否则这里的修改可能被覆盖。

本目录 `build.cmd` 更新 `release/`；`一键打包到根目录.cmd` 将单文件 exe 写入本目录根目录。原工程根目录的两个启动脚本使用的是 `bridge/release/LyricBridge.exe`，应通过原工程的“歌词桥备份到EXE并打包.cmd”更新。

本项目自身源码的开源许可证尚未指定；第三方依赖许可证见依赖声明。
