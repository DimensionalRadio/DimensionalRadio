<div align="center">

<img src="src/DimensionalRadio.App/Assets/app-logo.png" width="108" height="108" alt="次元电台 Logo" />

# 次元电台 · Dimensional Radio

**音乐不只是被播放，它也可以是一个空间。**

一款面向 Windows 10 / 11 的桌面音乐联动工具——当你用喜爱的播放器听歌时，桌面壁纸自动切换至对应作品场景，桌面演出、桌面歌词、音频频谱、多款挂件与外设 RGB 灯光随之同步律动。
（次元电台并不提供任何音频服务）

[![Release](https://img.shields.io/github/v/release/DimensionalRadio/DimensionalRadio?style=flat-square&label=version&color=6E78FF)](https://github.com/DimensionalRadio/DimensionalRadio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-5AB8FF?style=flat-square)](https://github.com/DimensionalRadio/DimensionalRadio)
[![.NET](https://img.shields.io/badge/.NET-10-8B5CF6?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-Apache--2.0-34D399?style=flat-square)](LICENSE)
[![CodeQL](https://img.shields.io/github/actions/workflow/status/DimensionalRadio/DimensionalRadio/codeql.yml?branch=main&style=flat-square&label=CodeQL)](https://github.com/DimensionalRadio/DimensionalRadio/actions/workflows/codeql.yml)

[更新日志](CHANGELOG.md) · [插件仓库与制作指南](https://github.com/DimensionalRadio/DimensionalRadio-Plugins) · [壁纸仓库与投稿](https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper) · [外观样式包](https://github.com/DimensionalRadio/DimensionalRadio-Themes) · [网页壁纸 SDK](https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper/blob/main/web-sdk/README.md) · [隐私政策](PRIVACY.md) · [开源许可](THIRD-PARTY-NOTICES.md)

<br />

<img src="docs/screenshots/hero-banner.jpg" width="960" alt="次元电台：3D 叠层预览" />

</div>

---

## 🖼️ 界面与效果预览

<p align="center">
  <img src="docs/screenshots/bento-overview.jpg" width="960" alt="次元电台全功能一览" />
</p>
<p align="center">
  <img src="docs/screenshots/show-showcase.jpg" width="960" alt="桌面演出 · 全息与黑胶双景" />
</p>
<p align="center">
  <img src="docs/screenshots/wallpaper-showcase.jpg" width="960" alt="壁纸中心 × 实时画质超分对比" />
</p>
<p align="center">
  <img src="docs/screenshots/widgets-showcase.jpg" width="960" alt="灵动岛与桌面挂件" />
</p>

<details>
<summary>展开查看单页高清界面截图</summary>

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/now-playing.jpg" alt="正在播放 · 无框逐字歌词墙" />
      <br />
      <sub><b>正在播放 · 歌词墙</b>（无框逐字歌词、封面氛围底与面积频谱）</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/now-playing-workbench.jpg" alt="正在播放 · 工作台" />
      <br />
      <sub><b>正在播放 · 工作台</b>（曲目识别、作品与场景手动关联）</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/quality-compare.jpg" alt="双路实时画质超分对比" />
      <br />
      <sub><b>画质对比</b>（原画 vs RTX VSR / 画面去色带 / AMD FSR / Anime4K）</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/wallpaper-center.jpg" alt="壁纸中心" />
      <br />
      <sub><b>壁纸中心</b>（在线瀑布流壁纸库与本地壁纸管理）</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/home.jpg" alt="主程序首页与快捷控制台" />
      <br />
      <sub><b>主程序首页</b>（当前场景、快捷控制台、桌面挂件总控与概览）</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/extensions.png" alt="扩展中心" />
      <br />
      <sub><b>扩展中心</b>（紧凑卡片网格、侧滑详情与设置抽屉）</sub>
    </td>
  </tr>
</table>

</details>

---

## ✨ 核心特性

- **听歌自动换桌面场景与流畅切换**
  自动监听 QQ 音乐、网易云音乐、Apple Music、Spotify、酷狗等主流播放器（基于 Windows SMTC），识别曲目所属作品，由内置 **libmpv** 流畅渲染视频 / 静图 / GIF 动态壁纸；支持多显示器独立渲染、**7 种壁纸切换动画**（淡入淡出 / 左滑 / 上滑 / 缩放淡出 / 擦除 / 随机 / 无）、自适应画质超分（RTX VSR / Intel VSR / AMD FSR / Anime4K / SDR 转 HDR）、**全链路 ICC 色彩管理**、桌面与锁屏静态图同步，以及**自动节能**（全屏 / 最大化 / 失焦 / 电池供电时暂停画面或停止并释放内存，同时作用于壁纸与桌面演出）。
- **网页壁纸引擎 1.4**
  基于 WebView2 + `window.dradio` 1.4 接口，把封面主色、逐字 / 逐行歌词、音频频谱与播控能力（含播放器进度跳转能力感知）带到交互式网页壁纸；支持桌面鼠标交互、目录随机媒体、自定义本地图片 / 视频背景，内置「专辑律动台」示例并兼容 Wallpaper Engine 网页壁纸属性配置。
- **桌面演出与可视化编辑器**
  内置**星轨、黑胶唱片、全息、警戒线、波普**五大演出预设，结合 D3D11 + DirectComposition 实时粒子 / 烟花 / 飘雪 / 星尘 / 词爆特效层；配备悬浮式可视化演出编辑器，可拖拽调参、自定义图层并导出 / 导入 `.drshow` 演出包。
- **外设 RGB 灯光联动**
  支持 **Corsair iCUE、Razer Chroma、ASUS Aura / ROG / TUF、Maxsun Sync、七彩虹、精粤、多款机械键盘（如 AULA F75 / F87 / F87 Pro / F99、Hero68HE Air 等）、蓝天 / 同方模具笔记本键盘背光**，以及 **Windows 动态光效（HID LampArray）**；支持壁纸接管或 4 种内置光效（单区 / 多区设备差异化适配）、静音 / 锁屏 / 休眠自动息灯与退出还原，并附带一键硬件诊断与疑难解答。
- **「正在播放」、切歌灵动岛、任务栏与听歌足迹**
  整窗封面氛围底、实时频谱、平滑切源的逐字 / 逐行歌词，内置网易云热评与麻枝准光玉纪念墙；切歌灵动岛支持常驻歌词条与悬停展开完整播控面板，点击播放器图标可唤起对应播放器；任务栏支持迷你控制器、封面进度显示（细线 / 注水）与悬停预览；纯本地记录听歌足迹并可生成分享卡片。
- **壁纸中心、外观样式包与扩展生态**
  内置「壁纸中心」支持在线动态 / 网页壁纸浏览、本地管理与社区投稿；外观样式包由独立仓库维护并在「设置 → 外观」统一浏览与安装，支持封面动态取色与挂件跟随换装；「扩展中心」全链路接入 **ECDSA P-256 数字签名、SHA-256 哈希与安全策略校验**，官方现已提供：
  - **歌词生态**：在线歌词（Apple 逐字 / 网易云 / QQ 音乐 / 酷狗 / LRCLIB）、本地歌词（LRC / ASS / SRT）、多行歌词面板、歌词时间轴偏移
  - **桌面美学**：桌面音频频谱（12 种样式）、媒体卡片、动态天气（实时天气粒子 + 音乐节拍联动）、性能监视器、辉光管时钟（含《命运石之门》世界线联动）
  - **远程与视频源**：远程遥控（局域网扫码直连控播、系统音量、壁纸演出与滚动歌词）、哔哩哔哩视频搜索、分 P 预览下载与清晰度重下
- **作品库、加密分享与整机备份**
  内置经典 ACGN 曲目识别包，支持作品 / 歌曲 / 场景本地管理与拖放本地视频一键配壁纸；支持短口令与 `.drpack` / `.drshow` / `.drweb` 加密校验分享包、`.drbackup` 整机配置备份与恢复，以及崩溃转储与一键诊断包导出。

---

## 🚀 快速上手

1. 前往 [Releases](https://github.com/DimensionalRadio/DimensionalRadio/releases) 下载最新安装包并运行（需 Windows 10 2004 及以上）。
2. 首次启动会经过 4 步欢迎引导，可即时预览深浅配色、选择扩展仓库镜像并了解各页面入口。
3. **libmpv 与网页壁纸引擎已随安装包内置、开箱即用**；打开 **「扩展中心」** 即可按需安装歌词、音频频谱、桌面挂件或 B 站视频源等扩展。
4. 打开你平时用的音乐播放器放一首歌——次元电台会自动识别曲目并切换桌面场景，也可以在「壁纸中心」挑选壁纸，或把任意本地视频/图片直接拖进主窗口，立即设为当前作品壁纸。

---

## 🎨 插件、壁纸与样式包生态

次元电台的插件仓库独立维护在 **[DimensionalRadio-Plugins](https://github.com/DimensionalRadio/DimensionalRadio-Plugins)**：

- **开发自己的插件**：查看 [插件开发 SDK 指南](https://github.com/DimensionalRadio/DimensionalRadio-Plugins/blob/main/sdk/README.md) 与 [API 接口参考](https://github.com/DimensionalRadio/DimensionalRadio-Plugins/blob/main/sdk/API.md)
- **制作自己的样式包**：独立维护在 **[DimensionalRadio-Themes](https://github.com/DimensionalRadio/DimensionalRadio-Themes)**，无需写代码，配好 `theme.json` 打成 `.zip` 即可在「设置 → 外观」浏览或导入
- **网页壁纸开发**：查看 [网页壁纸 SDK 文档](https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper/blob/main/web-sdk/README.md)，使用 `window.dradio` 1.4 接口接入封面取色、逐字歌词、频谱、播控与目录随机媒体
- **在线壁纸仓库与投稿**：独立维护在 **[Dimensional-Radio-wallpaper](https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper)**，可在客户端「壁纸中心 → 投稿壁纸」或仓库 [Issue 表单](https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper/issues/new?template=submit-wallpaper.yml) 分享壁纸

---

## 🛠️ 从源码构建

环境要求：Windows 10 2004+、[.NET 10 SDK](https://dotnet.microsoft.com/)。

```powershell
# 可选：拉取原生依赖（libmpv-2.dll 与 iCUE SDK DLL）
./scripts/fetch-mpv.ps1
./scripts/fetch-icue-sdk.ps1

# 编译并运行主程序
dotnet build DimensionalRadio.slnx
dotnet run --project src/DimensionalRadio.App

# 运行核心单元测试
dotnet test tests/DimensionalRadio.Core.Tests
```

更多模块分层说明见 [docs/architecture.md](docs/architecture.md)。

---

## 📄 隐私与许可证

- **隐私政策与使用须知**：见 [PRIVACY.md](PRIVACY.md)（支持联网同步最新版，政策更新时会提醒重新确认）。本软件无需登录账号，曲库与配置均保存在本机；匿名版本启动统计可在「设置 → 常规」随时关闭。
- **开源协议**：本项目以 **[Apache-2.0](LICENSE)** 协议开源（版权归 Gorden-86 所有，协议不授予“次元电台”商标与名称的使用权）。第三方开源组件与授权声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
