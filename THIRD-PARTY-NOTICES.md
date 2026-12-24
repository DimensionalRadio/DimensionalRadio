# 第三方组件与许可证

本项目自身以 Apache-2.0 许可证发布（见 `LICENSE`）。下面列出引入的组件、用途和许可证义务。

## 随程序一起分发的依赖

| 组件 | 版本 | 许可证 | 用途 |
|---|---|---|---|
| [Dubya.WindowsMediaController](https://github.com/DubyaDude/WindowsMediaController) | 2.5.6 | MIT | 系统媒体会话（SMTC）的接入层 |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | 11.0.0 | MIT | 本地曲库 |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL) | 3.0.5 | Apache-2.0 | SQLite 的原生绑定 |
| [SQLite](https://sqlite.org) | 3.53.4 | Public Domain | 数据库引擎（由 SQLitePCLRaw 带入） |
| [OpenccNetLib](https://github.com/laisuk/OpenccNet) | 1.7.0 | MIT | 繁简归一（词典内嵌在程序集里） |
| [System.Formats.Cbor](https://github.com/dotnet/runtime) | 11.0.1 | MIT | CBOR 编解码；11.0.1 修复高危 DoS 漏洞 CVE-2026-128145（更早抬版本是为避开 OpenccNetLib 带入的 8.0.0 公告） |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.4.0 | MIT | 界面层的属性变更与命令 |
| [Markdown.Xaml](https://github.com/theunrepentantgeek/Markdown.XAML) | 1.0.0 | MIT | 许可证、隐私政策弹窗里的 Markdown 渲染 |
| [QRCoder](https://github.com/codebude/QRCoder) | 1.6.0 | MIT | B 站扫码登录二维码（官方插件） |
| [Lyricify.Lyrics.Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | 0.2.1 | Apache-2.0 | 歌词搜索、LRC/QRC/KRC/TTML 解析（官方插件） |
| [NAudio.Wasapi](https://github.com/naudio/NAudio) | 3.1.0 | MIT | 桌面频谱的回环采集（官方插件） |
| [NVIDIA Image Scaling (`NVScaler.glsl`)](https://github.com/NVIDIAGameWorks/NVIDIAImageScaling) | 1.0 | MIT | 内置 NIS 锐化着色器 |
| [AMD FidelityFX Super Resolution (`FSR.glsl`)](https://github.com/GPUOpen-Effects/FidelityFX-FSR) | 1.0 | MIT | 内置 AMD FSR 空间超分着色器（mpv 移植版） |
| [Anime4K](https://github.com/bloc97/Anime4K) | 4.0.1 | MIT | 内置二次元动漫线条恢复与 2x 超分着色器 |
| [libmpv](https://github.com/DimensionalRadio/DimensionalRadio-Mpv) | 0.42.0（LGPL-only 自建构建） | **LGPL-2.1+** | 视频壁纸与预览的播放引擎。随安装包放在程序目录 `mpv/libmpv-2.dll`（附 `LICENSE.LGPL` 与构建信息），宿主经 C API 动态调用；源码与构建脚本见 fork 仓库，用户可自行替换兼容版本。 |
| [Microsoft.Web.WebView2](https://aka.ms/webview) | 1.0.4402.50 | BSD-3-Clause | 本地网页壁纸与 Wallpaper Engine 网页项目的渲染控件；运行时使用系统已安装的 Microsoft Edge WebView2 Runtime（Evergreen），未随安装包分发。 |
| [Corsair iCUE SDK](https://github.com/CorsairOfficial/cue-sdk) | 4.0.84（官方 redist 客户端库） | Corsair 官方 redistributable（SDK 包内未附单独许可证文件） | 壁纸灯效与 Corsair iCUE 通信的客户端库，随程序放在 `lighting/iCUESDK.x64_2019.dll`；仍要求用户本机安装并运行 iCUE。 |

MIT 与 Apache-2.0 都允许商用和闭源分发，要求保留版权与许可证声明。本项目在分发时随附本文件即满足署名要求。
官方插件的直接依赖还有 Windows SDK / WinRT 绑定、Newtonsoft.Json、SharpZipLib、ZstdSharp 等，
完整清单和各自许可证在插件仓库 `sdk/API.md` 与程序内「开源许可」中按插件列出。

## 其他说明

Lively Wallpaper 后端已经移除，项目不再通过命令行调用 Lively，也不再分发它的任何代码或二进制。

同类的观察项目（Gesso：MIT / Apache-2.0 双许可；VirtualPaper：GPL-3.0）目前没有引入，
只是技术跟踪，不构成依赖。

## 参考了实现思路的项目

| 项目 | 许可证 | 说明 |
|---|---|---|
| [AF Media Bar](https://github.com/af-desktop/AF-Media-Bar) | MIT | 标题清洗规则的部分用法参考了该项目，这部分是重写。<br>**网易云 / 酷狗的进程内存读取是直接移植的**：`ProcessMemory`、`MemoryPatternScanner`、`PeBuildFingerprint`、`ProcessIdentity`、`NetEase`、`KuGou` 及其构建表，去掉了歌词与来源仲裁部分。详见 `docs/af-media-bar-reuse.md`。 |
| [am-lyrics](https://github.com/binimum/am-lyrics) | MPL-2.0 | 歌词面板的逐字推进、弹簧、间奏呼吸和行间布局参考了该项目；代码按 WPF 重写，没有复制源文件。详见 `docs/reference-projects.md`。 |
| [nons-adapter-bilibili](https://github.com/Miaoyww/nons-adapter-bilibili) | MIT | B 站搜索、WBI 签名和下载协议对照了 `src/api.rs` / `src/wbi.rs`，只保留壁纸需要的最小接口。 |
| [netdisk-fast-download](https://github.com/qaiu/netdisk-fast-download) | MIT | QQ闪传与 QQ邮箱分享解析：`QqFlashParser` / `QqMailParser` 由 `QQscTool` / `QQTool` / `QQwTool`（commit `ab8b687`）移植到 C#，去掉 Vert.x 与 PanBase，改用 `HttpClient` 和 `System.Text.Json`。 |
| [Kxnrl/NetEase-Cloud-Music-DiscordRPC](https://github.com/Kxnrl/NetEase-Cloud-Music-DiscordRPC) | MIT | 上述内存读取代码的上游（AF 的 `Memory.cs` / `NetEase.cs` 注明改自该项目）。 |
| [VTB-LINK/Metabox-Nexus-PlayerCap](https://github.com/VTB-LINK/Metabox-Nexus-PlayerCap) | MIT | QQ 音乐当前歌曲精确时长（毫秒）读取的 `QQMusic.dll` 版本偏移表参考了该项目 `player/qqmusic/mem.go`，用 C# 重写为只读时长读取。 |
| [NollieL/SignalRgb_CN_Key](https://github.com/NollieL/SignalRgb_CN_Key) | 仓库未附许可证文件 | 国产机械键盘灯控的 HID 协议、型号和按键灯位表参考了该项目脚本，用 C# 重写为内置后端，不加载 JS、不复制脚本代码。 |

## 关于素材

程序不内置任何动画截图、音乐封面、壁纸或角色图像。曲库里的示范数据只有文字（作品名、歌名、歌手），
不含受版权保护的素材。用户自行指定的壁纸文件、播放器提供的封面，其版权归各自权利人，本项目不做分发。
