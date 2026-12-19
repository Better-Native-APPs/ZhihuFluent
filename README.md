<p align="center">
  <img src="src/Desktop/ZhihuFluent.App/Assets/Logo/StoreLogo.png" width="48" height="48" alt="ZhihuFluent" />
</p>

<h1 align="center">ZhihuFluent</h1>

<p align="center">
  <a href="https://github.com/Better-Native-APPs/ZhihuFluent/releases"><img src="https://img.shields.io/github/v/release/Better-Native-APPs/ZhihuFluent" alt="Release" /></a>
  <a href="https://github.com/Better-Native-APPs/ZhihuFluent/releases"><img src="https://img.shields.io/github/release-date/Better-Native-APPs/ZhihuFluent" alt="Release Date" /></a>
  <a href="https://github.com/Better-Native-APPs/ZhihuFluent/releases"><img src="https://img.shields.io/github/downloads/Better-Native-APPs/ZhihuFluent/total" alt="Downloads" /></a>
  <a href="https://github.com/Better-Native-APPs/ZhihuFluent/actions/workflows/release.yml"><img src="https://img.shields.io/github/actions/workflow/status/Better-Native-APPs/ZhihuFluent/release.yml?branch=main" alt="CI Status" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/Better-Native-APPs/ZhihuFluent" alt="License" /></a>
  <a href="#安装"><img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-blue" alt="Platform" /></a>
  <a href="https://github.com/Better-Native-APPs/ZhihuFluent/stargazers"><img src="https://img.shields.io/github/stars/Better-Native-APPs/ZhihuFluent" alt="Stars" /></a>
</p>

<p align="center">
  专为 Windows 打造的知乎第三方原生桌面阅读客户端，基于 WinUI 3 与 .NET 11，提供零 WebView2 的原生文档渲染与 Fluent Design 体验。
</p>

<p align="center">
  <a href="#特性">特性</a>
  &nbsp;&bull;&nbsp;
  <a href="#安装">安装</a>
  &nbsp;&bull;&nbsp;
  <a href="#从源码构建">从源码构建</a>
  &nbsp;&bull;&nbsp;
  <a href="#更新日志">更新日志</a>
  &nbsp;&bull;&nbsp;
  <a href="#免责声明">免责声明</a>
  &nbsp;&bull;&nbsp;
  <a href="#致谢">致谢</a>
</p>

<p align="center">
  独立开源项目，遵循 <a href="LICENSE">GPL-3.0</a> 许可协议。
</p>

---

## 特性

以下说明以当前仓库源码为准；各版本发布说明见 [Releases](https://github.com/Better-Native-APPs/ZhihuFluent/releases)。

### 原生界面与自适应阅读布局
- **WinUI 3 与 Fluent Design**：基于 Windows App SDK 与 .NET 11 构建，采用 Mica 窗口材质、DevWinUI Store 风格侧栏导航（推荐、热榜、关注、收藏、历史、消息与设置），支持跟随系统、浅色与深色主题。
- **自适应多栏布局**：正文阅读卡保持居中；宽屏下左侧固定问题上下文与当前作者信息栏，最右侧停靠实时评论侧栏（信息流页在宽屏下右侧固定热榜栏），并配备贴合正文右侧的悬浮交互坞；窗口收窄时评论区自动切换为悬浮评论浮层。
- **自定义排版与实时预览**：支持选择本机已安装的任意中英文字体并在设置页即时预览效果，可调节字号（12–32）、行高（20–60）、版心宽度（480–1100）以及「配图默认折叠省流」。

### 零 WebView2 原生文档渲染
- **完整 HTML / Markdown AST 渲染**：由 `ZhihuKernel`（AngleSharp）解析知乎内容为结构化文档树，经 `NativeZhihuDocumentRenderer` 以原生 WinUI 3 控件呈现，支持多级标题、段落、引用、Callout 提示块、有序/无序/任务列表、折叠区块、脚注、普通与富文本表格、链接卡片与分隔线。
- **纯 C# 多语言代码高亮**：内置零外部依赖的 `CodeSyntaxHighlighter`，覆盖 28 种常见编程语言与配置格式，随浅色/深色主题自动切换语法配色。
- **矢量数学公式**：通过 `NativeMathSvgRasterizer` 对知乎公式 SVG 进行 XML 白名单净化，并使用 SkiaSharp / Svg.Skia 按当前显示器 DPI 与主题前景色实时栅格化。
- **内联视频播放与图片灯箱**：正文内嵌视频经 `lens.zhihu.com` 解析播放地址后直接由原生 `MediaPlayerElement` 播放；图片支持点击打开应用内灯箱查看原图、复制链接或在浏览器中打开。
- **划线评论与评论区互动**：支持正文段落级划线高亮与交互浮层（赞同、查看对应划线评论）；评论区支持官方表情贴纸（`ZhihuStickerService`）、`@提及` 解析、楼中楼展开以及发表与回复评论。

### 效率工具与 Windows 系统集成
- **顶栏固定栏（TitleBar Pinner）**：位于标题栏用户头像旁，可将回答、文章、问题、专栏、用户主页或任意 HTTP/HTTPS 链接固定至快捷列表（最多 60 项，本地持久化），支持从剪贴板一键粘贴并自定义标题。
- **站内链接路由与快捷操作**：`ZhihuLinkParser` 与 `ZhihuLinkRouter` 自动解包 `link.zhihu.com` 跳转并在应用内打开回答、问题、文章与搜索结果，站外链接交由系统浏览器打开；支持 `Ctrl+L` 聚焦搜索、`F5` / `Ctrl+R` 刷新、`Esc` / `Alt+←` / 鼠标侧键返回。
- **本地记录与收藏**：内置本地浏览历史（最多保留 200 条）与本地书签，并与账号云端收藏夹互补浏览。
- **登录与本地凭据保护**：原生提供账号密码、短信验证码与知乎 App 扫码登录，遇风控验证或登录异常时提供网页辅助登录窗口兜底；登录 Cookie 使用 Windows DPAPI（`CurrentUser`）加密保存于本地应用数据目录。
- **轻量前台通知、托盘与原生分享**：
  - 集成 Windows 11 原生系统分享面板（`IDataTransferManagerInterop`）。
  - 支持系统托盘图标与可选「关闭时最小化到托盘」。
  - 提供纯前台轻量 Windows 原生 Toast 通知：仅在应用运行且已登录时按可配置间隔（默认 5 分钟，范围 2–60 分钟）轮询，配合本地去重记录避免重复推送，不注册后台常驻服务。
  - 全应用完善 Windows UI Automation（UIA）语义名称、标题层级与状态变更播报（`AccessibilityAnnouncer`），改善读屏与键盘无障碍体验。

## 安装

支持 **Windows 10（Build 19041 及以上）** 和 **Windows 11（x64）**。

1. 从 [ZhihuFluent Releases](https://github.com/Better-Native-APPs/ZhihuFluent/releases) 下载 `ZhihuFluent-<version>.zip` 并完整解压到普通本地文件夹。
2. 双击解压目录中的 **`安装 ZhihuFluent.cmd`**（不要右键「以管理员身份运行」）。
3. 首次安装会弹出一次 UAC 确认，仅将 **Better Native APPs** 统一发行商公钥证书（`BetterNativeAPPs.cer`）导入 `LocalMachine\TrustedPeople`（不导入 `Root`），随后以普通用户身份部署离线 Windows App Runtime 框架与应用。

### Windows 原生自动更新

- **Windows 11**：正式版安装包内嵌 `Update.appinstaller`（`uap13:AutoUpdate`），由系统在启动时及后台自动检查更新、验证签名并同步拉取框架依赖与应用更新。已信任 `Better Native APPs` 发行商证书的 Windows 11 用户，也可直接下载 Release 中的 `Update.appinstaller` 双击在线安装。
- **Windows 10 / 离线安装**：下载新版 `ZhihuFluent-<version>.zip` 解压后重新双击 `安装 ZhihuFluent.cmd` 即可。

安装后可通过开始菜单启动，也可在终端通过应用执行别名 `zhihufluent.exe` 或协议链接 `zhihufluent://` 唤起。

## 从源码构建

### 环境要求
- Windows 10 / 11（x64）
- 支持 .NET 11 的 Visual Studio 或 Build Tools（含 MSBuild 与桌面开发组件）
- Windows SDK x64 工具（包含 `makeappx.exe` 与 `signtool.exe`，打包 MSIX 时需要）
- `.NET SDK` 版本以 [`global.json`](global.json) 为准（基线 `11.0.101`，`latestPatch` 向前滚动）

解决方案为 [`ZhihuFluent.sln`](ZhihuFluent.sln)，核心库 [`src/Libs/ZhihuKernel`](src/Libs/ZhihuKernel) 作为源码项目直接引用，无需额外子模块。

### 获取源码与运行测试

```powershell
git clone https://github.com/Better-Native-APPs/ZhihuFluent.git
cd ZhihuFluent

# 运行 ZhihuKernel 单元测试
dotnet test tests/ZhihuKernel.Tests/ZhihuKernel.Tests.csproj
```

### 编译与本地运行（非打包开发模式）

```powershell
# 编译 Debug x64（可传入 -Configuration Release）
.\scripts\build.ps1

# 启动已编译的可执行文件
.\scripts\run.ps1
```

### 构建并签名 MSIX 安装包

`scripts/Build-Msix.ps1` 会自动发布自包含（Self-Contained）x64 产物、整理清单布局、调用 `makeappx.exe` 打包并使用本地代码签名证书签名，产物输出至 `artifacts/msix/x64/ZhihuFluent_<version>_x64.msix`：

```powershell
# 使用本机已信任的代码签名证书构建 Release x64 MSIX
.\scripts\Build-Msix.ps1

# 指定证书指纹并在构建后直接安装到本机
.\scripts\Build-Msix.ps1 -Configuration Release -CertificateThumbprint <证书指纹> -Install
```

## 更新日志

版本更新记录见 [CHANGELOG.md](CHANGELOG.md)。

## 免责声明

- **ZhihuFluent** 是独立的第三方开源桌面客户端，与知乎（Zhihu Inc.）没有任何隶属、授权或合作关系。
- 应用仅通过用户本人登录会话与公开接口提供本地桌面阅读与浏览体验，请在使用过程中遵守目标平台的服务条款与社区规范。
- 本项目按 [GNU General Public License v3.0](LICENSE) 协议开源，按「原样（AS IS）」提供，不附带任何明示或暗示担保。

## 致谢

- [Windows App SDK](https://github.com/microsoft/windowsappsdk) / [WinUI 3](https://github.com/microsoft/microsoft-ui-xaml)
- [CommunityToolkit](https://github.com/CommunityToolkit/Windows) · [DevWinUI](https://github.com/ghost1372/DevWinUI) · [FluentIcons](https://github.com/davidxuang/FluentIcons) · [WinUIEx](https://github.com/dotMorten/WinUIEx) · [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon)
- [AngleSharp](https://github.com/AngleSharp/AngleSharp) · [SkiaSharp](https://github.com/mono/SkiaSharp) · [Svg.Skia](https://github.com/wieslawsoltes/Svg.Skia) · [QRCoder](https://github.com/codebude/QRCoder)
