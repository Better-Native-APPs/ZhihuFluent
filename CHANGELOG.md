# 变更日志

本项目遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 规范。

## [1.2612.1.0] - 2026-12-19

> **ZhihuFluent 首个公开版本发布**：面向 Windows 10 / 11（x64）的纯原生 WinUI 3 + .NET 11 知乎第三方桌面阅读客户端，内置零 WebView2 原生文档 AST 渲染引擎与 Fluent Design 自适应多栏阅读体验。

### 新增

#### 核心架构与界面
- **纯原生 WinUI 3 桌面端**：基于 Windows App SDK 2.7.2 与 .NET 11 构建，采用 Mica 窗口材质、DevWinUI Store 风格侧栏导航（推荐、热榜、关注、收藏、历史、消息与设置），支持跟随系统、浅色与深色外观主题。
- **独立核心库 `ZhihuKernel`**：封装请求签名（`ZhihuZse96Signer`）、会话管理、信息流、热榜、问题/回答/文章详情、评论与划线评论、搜索、收藏夹与消息通知服务，并配套 `ZhihuKernel.Tests` 单元测试套件。
- **自适应多栏阅读与浏览布局**：正文阅读卡始终居中；宽屏模式下自动展示左侧问题上下文与作者信息栏、最右侧实时评论侧栏（信息流宽屏下右侧固定知乎热榜栏），搭配贴合阅读区右侧的悬浮交互坞；窗口较窄时评论区自动切换为悬浮评论浮层。
- **正文排版自定义**：设置页支持枚举并切换本机已安装中英文字体、提供排版实时预览，可自定义字号、行高、阅读版心宽度与「配图默认折叠省流」。

#### 零 WebView2 原生文档渲染与社区互动
- **原生文档 AST 渲染引擎（`NativeZhihuDocumentRenderer`）**：通过 AngleSharp 解析知乎 HTML 为结构化文档模型，以原生 WinUI 3 控件渲染标题、段落、引用、Callout 提示块、有序/无序/任务列表、折叠区块、脚注、普通及富文本表格、链接卡片与分隔线。
- **纯 C# 多语言代码高亮（`CodeSyntaxHighlighter`）**：零依赖单遍扫描词法高亮，支持 28 种常见编程语言与格式，并提供浅色/深色双配色方案。
- **矢量数学公式渲染（`NativeMathSvgRasterizer`）**：对公式 SVG 进行严格 XML 净化并通过 SkiaSharp / Svg.Skia 按当前显示器 DPI 与主题前景色高清晰度栅格化。
- **内联视频与图片灯箱**：支持经 `lens.zhihu.com` 解析正文视频流并使用原生 `MediaPlayerElement` 就地播放；图片支持应用内灯箱查看原图、复制链接与外部浏览器打开。
- **划线评论与评论区功能**：支持知乎正文段落级划线高亮及交互浮层（赞同与查看对应划线评论）；评论区支持官方表情贴纸（`ZhihuStickerService`）、`@提及` 解析、楼中楼加载以及发表与回复评论。
- **内容互动**：支持回答赞同/反对/感谢、问题关注与「好问题」标记、作者关注及个人主页浏览。

#### 效率、安全与 Windows 生态集成
- **顶栏固定栏（TitleBar Pinner）**：位于标题栏头像旁，支持快捷固定回答、文章、问题、专栏、用户主页或任意 HTTP/HTTPS 网址（最多 60 项，本地原子持久化），并支持从剪贴板粘贴添加与自定义标题。
- **站内链接路由**：`ZhihuLinkParser` 与 `ZhihuLinkRouter` 自动解包 `link.zhihu.com` 外链跳转并在应用内直接导航至回答、问题、文章与搜索结果；支持 `zhihufluent://` 协议与应用执行别名 `zhihufluent.exe`。
- **本地阅读历史与书签**：提供本地浏览历史记录（上限 200 条，支持单条删除与清空）及本地书签，与账号云端收藏夹配合使用。
- **多方式登录与 DPAPI 加密**：原生支持密码登录、短信验证码登录与知乎 App 扫码登录（`QRCoder`），遇风控挑战时提供网页辅助登录兜底；登录 Cookie 经 Windows DPAPI（`CurrentUser`）加密后持久化存储。
- **Windows 原生系统能力**：
  - 支持 Windows 11 原生分享面板（`IDataTransferManagerInterop`）。
  - 支持系统托盘与可选「关闭时最小化到托盘」。
  - 提供纯前台轻量 Windows 原生 Toast 通知轮询（默认 5 分钟，2–60 分钟可调）与持久化去重记录，无后台常驻服务，并支持设置页发送测试通知。
  - 全应用实现 Windows UI Automation（UIA）无障碍标签、标题层级与实时状态播报（`AccessibilityAnnouncer`）。
- **构建与打包脚本**：提供 `scripts/build.ps1`、`scripts/run.ps1` 与自包含 x64 MSIX 打包签名脚本 `scripts/Build-Msix.ps1`。
