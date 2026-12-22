# AGENTS.md — PhotoViewer

> 本文件只做入口索引，详细上下文按任务与目录读取。各级 `AGENTS.md` 与 `DEV.md` 只维护长期有效的职责、约束和操作方式；任务过程、阶段状态、验收结果及待办写入 `Plans/`，设计验收状态写入 `Design/status.md`。

## 项目概览

PhotoViewer 是面向摄影师的跨平台选片应用（JPG/HEIF 浏览、评分写回 RAW、键盘优先）。技术栈为 .NET 10 + ReactiveUI；共享代码在 `PhotoViewer/`，Windows / macOS / iOS / Android 为原生平台头工程。共享工程不依赖任何 UI 框架，平台能力在启动时注入。`PhotoViewer.Web/` 是只依据 `Design/` 实现的浏览器参考壳（纯 JS，不链接 .NET 代码）。

## 文档入口

- 产品范围、截图与支持格式：[README.md](README.md)
- 构建、运行与发布：[DEV.md](DEV.md)（统一使用 VS Code Tasks）
- **后台架构导览与代码落点地图（由浅入深：B0–B4 分层、依赖 DAG、五大边界与逻辑速查）**：[docs/backend-architecture.md](docs/backend-architecture.md)
- **后台系统架构与行为规范（约束性契约与参数真源：ARCH/STOR/IDEN/DATA/EXIF/RSYNC/DEC/CACHE/MEM/AI/CONF/APP）**：[Design/backend/README.md](Design/backend/README.md)
- 跨模块端到端流程与四端原生看图链路（§4–§6）：[Design/architecture.md](Design/architecture.md)
- **设计规范总则（UI 改动先改设计再四端执行、设计 ID、令牌、Web 参考壳）**：[Design/README.md](Design/README.md)
- UI 行为规则、平台实现与验收状态：[Design/spec/](Design/spec/00-principles.md) · [Design/platforms.md](Design/platforms.md) · [Design/status.md](Design/status.md)
- 当前重构进度、分支与下一步：[Plans/native-rebuild-handoff.md](Plans/native-rebuild-handoff.md) · 收尾阶段：[Plans/native-rebuild-phase-6.md](Plans/native-rebuild-phase-6.md)
- AI 训练独立仓（需另克隆到 `Training/`，主库忽略）：[PhotoViewer-Training](https://github.com/XiaoJHcc/PhotoViewer-Training)

## 项目结构

```text
Assets/                       # 应用图标双源图（透明前景与纯背景图层）
docs/                         # 架构导览与代码落点文档（docs/backend-architecture.md）
PhotoViewer/                  # 共享工程（net10.0）：B0–B3 核心/视图模型/Bootstrap + Debug/压测专属 StressFlipDriver.cs（无 UI 框架依赖）
PhotoViewer.Windows/          # B4 Windows 头工程：WinUI 3 原生壳
PhotoViewer.Mac/              # B4 macOS 头工程：AppKit + Metal 原生壳
PhotoViewer.Apple/            # B4 Apple 专属共享源（解码/Metal/验收，链接进 Mac/iOS）
PhotoViewer.Shared/           # B4 跨壳纯 C# 共享源（几何/命令表，链接进 Mac/iOS/Android/Windows）
PhotoViewer.Heif/             # B4 libheif 色彩解码共享源（链接进 Windows/Android/Tools，Apple 不链接）
PhotoViewer.iOS/              # B4 iOS / iPadOS 头工程：UIKit + Metal 原生壳
PhotoViewer.Android/          # B4 Android 头工程：原生壳（Bootstrap/主题/门面）
PhotoViewer.Android.Backdrop/ # Android 独立类库：Backdrop 多层录制、光学、G2 形状与交互移植
PhotoViewer.Web/              # Web 参考壳：只依据 Design/ 实现的主屏（ES module，零依赖，合成照片）
PhotoViewer.RawDevelop.Native/ # RAW 调色原生引擎：锁版 RAWmakase 受控 Fork 与 pvrawdevelop 窄 C ABI
Tools/                        # 诊断、契约/架构门禁与维护工具
Fixtures/                     # 验收素材（色卡/HEIF/RAW，四端验收与 Core 契约自检共用）
Training/                     # AI 训练独立 git 仓库（主库忽略）
Design/                       # 设计规范（UI spec/令牌、后台规范 backend/、跨模块流程 architecture.md 与状态）
Plans/                        # 方案、阶段清单与任务进度
release/                      # 分发包（历史与当前）与打包过程产物（iOS 稳定安装源、最近一次 TestFlight 归档）
artifacts/                    # 本机验收证据与可再生产物（报告/截图/诊断，不入库）
```

## 模块手册（按 B0–B4 分层索引）

> 共享工程整体索引、构建分版边界与根目录文件见 [PhotoViewer/AGENTS.md](PhotoViewer/AGENTS.md)。

| 层级 | 目录 | 职责 |
|---|---|---|
| **共享总览** | [PhotoViewer/](PhotoViewer/AGENTS.md) | 共享核心工程总览：分版排除清单、压测条件编译、根目录入口与 B0–B3 导航 |
| **B0** | [PhotoViewer/Core/Design/](PhotoViewer/Core/Design/AGENTS.md) | 生成令牌、文案目录、`CjkAutoSpacing` 与提示文本纯格式化（零内部依赖） |
| | [PhotoViewer/Core/Platform/](PhotoViewer/Core/Platform/AGENTS.md) | 应用数据根、UI 调度、性能预算、应用活跃闸、写盘追踪与装配冻结闸 |
| | [PhotoViewer/Core/Diagnostics/](PhotoViewer/Core/Diagnostics/AGENTS.md) | 结构化日志门面、日志工厂与私有滚动文件输出端（零内部依赖） |
| | [PhotoViewer/Core/Storage/](PhotoViewer/Core/Storage/AGENTS.md) | 存储纯契约（B0）与本地 IO 实现/头部预读/物化缓存（B1 `Core.Storage.IO`） |
| | [PhotoViewer/Core/Identity/](PhotoViewer/Core/Identity/AGENTS.md) | 照片身份探针规范化、L1–L3 确定性匹配与兼容指纹（零内部依赖） |
| | [PhotoViewer/Core/Imaging/](PhotoViewer/Core/Imaging/AGENTS.md) | 像素载体、色彩标签、方向/尺寸纯几何与纯像素置换（零内部依赖） |
| | [PhotoViewer/Core/Input/](PhotoViewer/Core/Input/AGENTS.md) | 冻结的平台中立手势模型与无状态 Apple 键盘映射（零内部依赖） |
| **B1** | [PhotoViewer/Core/Memory/](PhotoViewer/Core/Memory/AGENTS.md) | 内存压力状态机、缓冲池、解码票面、预算与准入 |
| | [PhotoViewer/Core/Database/](PhotoViewer/Core/Database/AGENTS.md) | SQLite 三库门面（`library.db` / `features.db` / `io_cache.db`）与写入通知 |
| | [PhotoViewer/Core/Settings/](PhotoViewer/Core/Settings/AGENTS.md) | 不可变设置、源生成 JSON 编解码、单写者仓库、命令目录与功能门控 |
| | [PhotoViewer/Core/Color/](PhotoViewer/Core/Color/AGENTS.md) | 色彩标签映射、JPEG 色域嗅探与线性/显示编码转换 |
| | [PhotoViewer/Core/Decoding/](PhotoViewer/Core/Decoding/AGENTS.md) | 解码调度、Skia 编解码、HEIF/RAW/展示解码端口与增强/直方图 |
| | [PhotoViewer/Core/Exif/](PhotoViewer/Core/Exif/AGENTS.md) | EXIF/XMP 读取、容器只读适配、原位安全改写与 Sony 解密 |
| | [PhotoViewer/Core/RawDevelop/](PhotoViewer/Core/RawDevelop/AGENTS.md) | DCP 语义指纹、LCP MD5、本地 Profile 目录与备份包、RAW 调色原生引擎端口与内存客户端 |
| **B2** | [PhotoViewer/Core/Library/](PhotoViewer/Core/Library/AGENTS.md) | 照片目录领域实体：`ImageFile`、`PhotoGroupMap` 与列表缩略图端口 |
| | [PhotoViewer/Core/Image/](PhotoViewer/Core/Image/AGENTS.md) | 展示缓存、加载会话、纯代理预取、缩略图服务与分析图租约 |
| | [PhotoViewer/Core/Rating/](PhotoViewer/Core/Rating/AGENTS.md) | 全来源评分事务、主屏评分协调器与星级同步引擎 |
| | [PhotoViewer/Core/AI/](PhotoViewer/Core/AI/AGENTS.md) | CV 网格、抖动判定与分析缓存；AI 版含 DINOv3 提取、索引与相似聚类 |
| | [PhotoViewer/Core/RawDevelopSession/](PhotoViewer/Core/RawDevelopSession/AGENTS.md) | RAW 调色单窗会话、D4 只读保护、sidecar 写回扇出、导出队列与渲染防抖 |
| **B3** | [PhotoViewer/Bootstrap/](PhotoViewer/Bootstrap/AGENTS.md) | 强类型 17 槽启动装配：平台端口注册、装配自检与冻结 |
| | [PhotoViewer/ViewModels/Hosting/](PhotoViewer/ViewModels/Hosting/AGENTS.md) | 由四端实现的宿主端口：外部打开通道、原生窗口/设置展示器与草稿会话 |
| | [PhotoViewer/ViewModels/Settings/](PhotoViewer/ViewModels/Settings/AGENTS.md) | 设置页视图模型（partial 分文件）与展示失效白名单 |
| | [PhotoViewer/ViewModels/Analysis/](PhotoViewer/ViewModels/Analysis/AGENTS.md) | 分析栏与诊断页呈现器：瓦片状态、宿主端口与诊断文本 |
| | [PhotoViewer/ViewModels/Tools/](PhotoViewer/ViewModels/Tools/AGENTS.md) | 工具页视图模型（EXIF 详情 / DINO·CV 诊断 / 星级同步） |
| | [PhotoViewer/ViewModels/Main/](PhotoViewer/ViewModels/Main/AGENTS.md) | 主屏组合根、打开协调、目录会话、文件栏/筛选/投影与命令视图模型 |
| **B4 共享源** | [PhotoViewer.Shared/](PhotoViewer.Shared/AGENTS.md) | 跨壳纯 C# 共享源：视口/主屏/胶片栏/控制栏/分析栏/相似面板/EXIF 表几何与命令表 |
| | [PhotoViewer.Apple/](PhotoViewer.Apple/AGENTS.md) | Apple 专属共享源：展示解码、Metal 渲染、Apple 验收与输入映射 |
| | [PhotoViewer.Heif/](PhotoViewer.Heif/AGENTS.md) | libheif 色彩解码共享源（链接进 Windows/Android/Tools，Apple 不链接） |
| **B4 原生壳** | [PhotoViewer.Windows/](PhotoViewer.Windows/AGENTS.md) | Windows 原生壳（WinUI 3 / D3D11）与平台适配接线 |
| | [PhotoViewer.Mac/](PhotoViewer.Mac/AGENTS.md) | macOS 原生壳（AppKit / Metal）与平台适配接线 |
| | [PhotoViewer.iOS/](PhotoViewer.iOS/AGENTS.md) | iOS / iPadOS 原生壳（UIKit / Metal）与平台适配接线 |
| | [PhotoViewer.Android/](PhotoViewer.Android/AGENTS.md) | Android 原生壳（EGL14/GLES / Material 3 / SAF）与平台适配接线 |
| **原生引擎** | [PhotoViewer.RawDevelop.Native/pvrawdevelop/](PhotoViewer.RawDevelop.Native/pvrawdevelop/README.md) | RAW 调色原生引擎：锁版 RAWmakase 受控 Fork、F16/P3 输出与 panic 隔离的窄 C ABI |
| **独立与工具** | [PhotoViewer.Android.Backdrop/](PhotoViewer.Android.Backdrop/AGENTS.md) | Android 独立类库：Backdrop 多层录制、光学、G2 形状与交互移植（零产品依赖） |
| | [PhotoViewer.Web/](PhotoViewer.Web/AGENTS.md) | Web 参考壳：只依据设计文档实现的主屏，在线试用与规范检验 |
| | [Tools/](Tools/AGENTS.md) | 诊断、契约与架构门禁自检、代码/令牌生成与打包扫描工具 |
| | [Training/](Training/AGENTS.md) | 训练数据、模型导出与数据契约 |