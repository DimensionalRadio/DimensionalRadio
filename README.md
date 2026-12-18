<div align="center">

<img src="src/DimensionalRadio.App/Assets/app-logo.png" width="108" height="108" alt="次元电台 Logo" />

# 次元电台 · Dimensional Radio

**音乐不只是被播放，它也可以是一个空间。**

一款面向 Windows 10 / 11 的桌面音乐联动工具——当你用喜爱的播放器听歌时，桌面壁纸自动切换至对应作品场景，桌面演出、桌面歌词、音频频谱与多款挂件随之同步律动。
（次元电台并不提供任何音频服务）

[![Release](https://img.shields.io/github/v/release/Gorden-86/DimensionalRadio?style=flat-square&label=version&color=6E78FF)](https://github.com/Gorden-86/DimensionalRadio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-5AB8FF?style=flat-square)](https://github.com/Gorden-86/DimensionalRadio)
[![.NET](https://img.shields.io/badge/.NET-10-8B5CF6?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-Apache--2.0-34D399?style=flat-square)](LICENSE)
[![CodeQL](https://img.shields.io/github/actions/workflow/status/Gorden-86/DimensionalRadio/codeql.yml?branch=main&style=flat-square&label=CodeQL)](https://github.com/Gorden-86/DimensionalRadio/actions/workflows/codeql.yml)

[更新日志](CHANGELOG.md) · [插件仓库与制作指南](https://github.com/Gorden-86/DimensionalRadio-Plugins) · [壁纸仓库与投稿](https://github.com/Gorden-86/Dimensional-Radio-wallpaper) · [隐私政策](PRIVACY.md) · [开源许可](THIRD-PARTY-NOTICES.md)

<br />

<img src="docs/screenshots/hero-banner.jpg" width="960" alt="次元电台：3D 叠层预览" />

</div>

---

## 🖼️ 界面与效果预览

<p align="center">
  <img src="docs/screenshots/bento-overview.jpg" width="960" alt="次元电台 v1.1.1 全功能一览" />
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

- **听歌自动换桌面场景**
  自动监听 QQ 音乐、网易云音乐、Apple Music、Spotify、酷狗等主流播放器（基于 Windows SMTC），识别正在播放的曲目所属作品，由内置 **libmpv** 流畅渲染视频 / 图片动态壁纸，支持多显示器、全屏应用自动暂停、自适应超分画质增强（RTX VSR / Intel VSR / AMD FSR / Anime4K / SDR 转 HDR）与进度同步。
- **桌面演出与 D3D11 实时特效**
  内置黑胶唱片、全息舞台等多套演出预设，结合 D3D11 + DirectComposition 粒子/烟花/飘雪/星尘/词爆等实时特效层，可独立调节亮度、频谱、歌词与特效强度。
- **沉浸式「正在播放」、切歌灵动岛与任务栏控制器**
  整窗封面高斯模糊氛围底、底部实时音频频谱、逐字/逐行歌词与手动关联作品/场景；切歌时弹出灵动岛通知，支持常驻歌词条、悬停展开波浪进度条与完整播控面板，点击播放器图标可直接唤起对应播放器；同步支持任务栏常驻迷你控制器（随歌词行时长滚动、Win10/Win11 智能避让与位置锁定）。
- **壁纸中心与丰富扩展生态**
  内置「壁纸中心」提供在线动态壁纸浏览下载、本地壁纸管理与社区投稿；内置「扩展中心」一键发现、安装与更新扩展，所有插件均经过 MD5 与契约校验。官方现已提供：
  - **歌词生态**：在线歌词（Apple 逐字 / 网易云 / QQ 音乐 / 酷狗 / LRCLIB）、本地歌词（LRC / ASS / SRT）、多行歌词面板、歌词时间轴偏移
  - **桌面美学**：桌面音频频谱（12 种样式）、媒体卡片、动态天气（实时天气粒子 + 音乐节拍联动）、性能监视器、辉光管时钟（含《命运石之门》世界线联动）
  - **远程与视频源**：远程遥控（局域网扫码直连控播、系统音量、壁纸演出与滚动歌词）、哔哩哔哩视频搜索、分 P 预览下载与清晰度重下
- **统一外观与封面动态配色**
  支持内置配色方案、可导入 `.zip` 样式包（含自定义配色、窗口背景图与左侧导航图标），以及**强调色跟随当前歌曲封面主色**——主程序与开启「跟随程序主题」的桌面挂件实时同步换装。
- **作品库与分享口令**
  内置经典 ACGN 曲目识别包，支持作品/歌曲/场景本地管理、拖放本地视频一键配壁纸，以及通过短口令或 `.drpack` 分享包与同好互换作品配置。

---

## 🚀 快速上手

1. 前往 [Releases](https://github.com/Gorden-86/DimensionalRadio/releases) 下载最新安装包并运行（需 Windows 10 2004 及以上）。
2. 首次启动会经过 4 步欢迎引导，可即时预览深浅配色、选择扩展仓库镜像并了解各页面入口。
3. 打开 **「扩展中心」**，安装 **libmpv 运行时**（用于视频动态壁纸）以及你喜欢的歌词、频谱或桌面挂件插件。
4. 打开你平时用的音乐播放器放一首歌——次元电台会自动识别曲目并切换桌面场景，也可以在「壁纸中心」挑选壁纸，或把任意本地视频/图片直接拖进主窗口，立即设为当前作品壁纸。

---

## 🎨 插件与样式包生态

次元电台的插件仓库独立维护在 **[DimensionalRadio-Plugins](https://github.com/Gorden-86/DimensionalRadio-Plugins)**：

- **开发自己的插件**：查看 [插件开发 SDK 指南](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/README.md) 与 [API 接口参考](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/API.md)
- **制作自己的样式包**：无需写代码，配好 `theme.json` 打成 `.zip` 即可导入，查看 [样式包制作指南](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/themes/README.md)
- **在线壁纸仓库与投稿**：独立维护在 **[Dimensional-Radio-wallpaper](https://github.com/Gorden-86/Dimensional-Radio-wallpaper)**，可在客户端「壁纸中心 → 投稿壁纸」或仓库 [Issue 表单](https://github.com/Gorden-86/Dimensional-Radio-wallpaper/issues/new?template=submit-wallpaper.yml) 分享壁纸

---

## 🛠️ 从源码构建

环境要求：Windows 10 2004+、[.NET 10 SDK](https://dotnet.microsoft.com/)。

```powershell
# 编译并运行主程序
dotnet build DimensionalRadio.slnx
dotnet run --project src/DimensionalRadio.App

# 运行核心单元测试
dotnet test tests/DimensionalRadio.Core.Tests
```

更多模块分层说明见 [docs/architecture.md](docs/architecture.md)。

---

## 📄 隐私与许可证

- **隐私政策**：见 [PRIVACY.md](PRIVACY.md)。本软件无需登录账号，曲库与配置均保存在本机；匿名版本启动统计可在「设置 → 常规」随时关闭。
- **开源协议**：本项目以 **[Apache-2.0](LICENSE)** 协议开源（版权归 Gorden-86 所有，协议不授予“次元电台”商标与名称的使用权）。第三方开源组件与授权声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
