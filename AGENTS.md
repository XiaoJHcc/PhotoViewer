# AGENTS.md — PhotoViewer

> 本文件只做入口索引，详细上下文按任务与目录读取。各级 `AGENTS.md` 与 `DEV.md` 只维护长期有效的职责、约束和操作方式；任务过程、阶段状态、验收结果及待办写入 `Plans/`，设计验收状态写入 `Design/status.md`。

## 项目概览

PhotoViewer 是面向摄影师的跨平台选片应用（JPG/HEIF 浏览、评分写回 RAW、键盘优先）。技术栈为 .NET 10 + ReactiveUI；共享代码在 `PhotoViewer/`，Windows / macOS / iOS / Android 为原生平台头工程。共享工程不依赖任何 UI 框架，平台能力在启动时注入。`PhotoViewer.Web/` 是只依据 `Design/` 实现的浏览器参考壳（纯 JS，不链接 .NET 代码）。

## 文档入口

- 产品范围、截图与支持格式：[README.md](README.md)
- 构建、运行与发布：[DEV.md](DEV.md)（统一使用 VS Code Tasks）
- 跨模块架构、平台差异与关键流程：[Design/architecture.md](Design/architecture.md)
- **后台系统架构与行为规范（B0–B4 分层、存储/身份/三库/评分/解码/缓存/内存/AI/设置/装配）**：[Design/backend/README.md](Design/backend/README.md)
- **设计规范总则（UI 改动先改设计再四端执行、设计 ID、令牌、Web 参考壳）**：[Design/README.md](Design/README.md)
- UI 行为规则、平台实现与验收状态：[Design/spec/](Design/spec/00-principles.md) · [Design/platforms.md](Design/platforms.md) · [Design/status.md](Design/status.md)
- 当前重构进度、分支与下一步：[Plans/native-rebuild-handoff.md](Plans/native-rebuild-handoff.md) · 收尾阶段：[Plans/native-rebuild-phase-6.md](Plans/native-rebuild-phase-6.md)
- AI 训练独立仓（需另克隆到 `Training/`，主库忽略）：[PhotoViewer-Training](https://github.com/XiaoJHcc/PhotoViewer-Training)

## 项目结构

```text
Assets/                       # 应用图标双源图（透明版与有色背景版）
PhotoViewer/                  # 共享工程：Core（含自动生成的 Core/Design/DesignTokens.g.cs，禁手改）、ViewModels、StressFlipDriver.cs（压测驱动器）、Assets（无 UI 框架依赖）
PhotoViewer.Windows/          # Windows 头工程：WinUI 3 原生壳
PhotoViewer.Mac/              # macOS 头工程：AppKit + Metal 原生壳
PhotoViewer.Apple/            # Apple 专属共享源（解码/Metal/验收，链接进 Mac/iOS）
PhotoViewer.Shared/           # 跨壳纯 C# 共享源（几何/命令表，链接进 Mac/iOS/Android/Windows）
PhotoViewer.Heif/             # libheif 色彩解码共享源（链接进 Windows/Android/Tools，Apple 不链接）
PhotoViewer.iOS/              # iOS / iPadOS 头工程：UIKit + Metal 原生壳
PhotoViewer.Android/          # Android 头工程：原生壳（Bootstrap/主题/门面）
PhotoViewer.Android.Backdrop/ # Android 独立类库：Backdrop 多层录制、光学、G2 形状与交互移植
PhotoViewer.Web/              # Web 参考壳：只依据 Design/ 实现的主屏（ES module，零依赖，合成照片）
Tools/                        # 诊断与维护工具
Fixtures/                     # 验收素材（色卡/HEIF/RAW，四端验收与 Core 契约自检共用）
Training/                     # AI 训练独立 git 仓库（主库忽略）
Design/                       # 设计规范（总则/spec/令牌）、架构说明与验收状态
Plans/                        # 方案、阶段清单与任务进度
release/                      # 分发包（历史与当前）与打包过程产物（iOS 稳定安装源、最近一次 TestFlight 归档）
artifacts/                    # 本机验收证据与可再生产物（报告/截图/诊断，不入库）
```

## 模块手册

| 目录 | 职责 |
|---|---|
| [PhotoViewer/Core/AI/](PhotoViewer/Core/AI/AGENTS.md) | DINOv3 特征索引、CV 网格与相似聚类 |
| [PhotoViewer/Core/Color/](PhotoViewer/Core/Color/AGENTS.md) | 色彩标签与线性/显示编码转换 |
| [PhotoViewer/Core/Diagnostics/](PhotoViewer/Core/Diagnostics/AGENTS.md) | 结构化日志门面、日志工厂与私有滚动文件输出端 |
| [PhotoViewer/Core/Database/](PhotoViewer/Core/Database/AGENTS.md) | SQLite 照片缓存、指纹与特征表 |
| [PhotoViewer/Core/Decoding/](PhotoViewer/Core/Decoding/AGENTS.md) | 解码调度、编解码器、HEIF/RAW 门面与解码端口 |
| [PhotoViewer/Core/Exif/](PhotoViewer/Core/Exif/AGENTS.md) | EXIF/XMP 读写与标签解析 |
| [PhotoViewer/Core/Identity/](PhotoViewer/Core/Identity/AGENTS.md) | 照片身份探针规范化、L1–L3 确定性匹配与 Enrich 补齐 |
| [PhotoViewer/Core/Image/](PhotoViewer/Core/Image/AGENTS.md) | 展示缓存、加载会话、预取、缩略图服务与分析图租约 |
| [PhotoViewer/Core/Imaging/](PhotoViewer/Core/Imaging/AGENTS.md) | 像素载体、色彩标签、方向/尺寸纯几何与纯像素置换 |
| [PhotoViewer/Core/Input/](PhotoViewer/Core/Input/AGENTS.md) | 平台中立手势与快捷键模型 |
| [PhotoViewer/Core/Library/](PhotoViewer/Core/Library/AGENTS.md) | 照片目录领域实体：`ImageFile`、`PhotoGroupMap` 与列表缩略图端口 |
| [PhotoViewer/Core/Memory/](PhotoViewer/Core/Memory/AGENTS.md) | 内存压力状态机、缓冲池、解码票面、预算与准入 |
| [PhotoViewer/Core/Platform/](PhotoViewer/Core/Platform/AGENTS.md) | 性能预算、应用活跃闸、平台能力抽象与端口冻结闸 |
| [PhotoViewer/Core/Rating/](PhotoViewer/Core/Rating/AGENTS.md) | 全来源评分事务与星级同步 |
| [PhotoViewer/Core/Settings/](PhotoViewer/Core/Settings/AGENTS.md) | JSON 设置持久化、命令目录与功能开放策略 |
| [PhotoViewer/Core/Storage/](PhotoViewer/Core/Storage/AGENTS.md) | 存储引用与文件选择器抽象 |
| [PhotoViewer/Bootstrap/](PhotoViewer/Bootstrap/AGENTS.md) | 强类型启动装配：平台端口注册、装配自检与冻结 |
| [PhotoViewer/ViewModels/Main/](PhotoViewer/ViewModels/Main/AGENTS.md) | 主窗口外壳、文件源、胶片栏/筛选/相似聚类与命令视图模型 |
| [PhotoViewer/ViewModels/Analysis/](PhotoViewer/ViewModels/Analysis/AGENTS.md) | 分析栏与诊断页呈现器：瓦片状态、宿主端口与诊断文本 |
| [PhotoViewer/ViewModels/Settings/](PhotoViewer/ViewModels/Settings/AGENTS.md) | 设置页视图模型（partial 分文件） |
| [PhotoViewer/ViewModels/Tools/](PhotoViewer/ViewModels/Tools/AGENTS.md) | 工具页视图模型 |
| [PhotoViewer/ViewModels/Hosting/](PhotoViewer/ViewModels/Hosting/AGENTS.md) | 由四端实现的宿主端口：外部打开通道、原生窗口/设置展示器与设置草稿会话 |
| [PhotoViewer.Apple/](PhotoViewer.Apple/AGENTS.md) | Apple 专属共享源：展示解码、Metal 渲染、Apple 验收与输入映射 |
| [PhotoViewer.Shared/](PhotoViewer.Shared/AGENTS.md) | 跨壳纯 C# 共享源：视口/主屏/胶片栏/控制栏/分析栏/相似面板/EXIF 表几何与命令表 |
| [PhotoViewer.Heif/](PhotoViewer.Heif/AGENTS.md) | 共享源：libheif 软件解码的色彩/位深口径（ICC 优先、nclx、48 位平面、PQ/HLG 拒绝）与显示朝向几何 |
| [PhotoViewer.Mac/](PhotoViewer.Mac/AGENTS.md) | macOS 原生壳与平台接线 |
| [PhotoViewer.iOS/](PhotoViewer.iOS/AGENTS.md) | iOS / iPadOS 原生壳与平台接线 |
| [PhotoViewer.Android/](PhotoViewer.Android/AGENTS.md) | Android 原生壳（Bootstrap/主题/门面）与平台接线 |
| [PhotoViewer.Android.Backdrop/](PhotoViewer.Android.Backdrop/AGENTS.md) | Android 独立类库：Backdrop 多层录制、光学、G2 形状与交互移植（不引用产品工程） |
| [PhotoViewer.Windows/](PhotoViewer.Windows/AGENTS.md) | Windows 原生壳与平台接线 |
| [PhotoViewer.Web/](PhotoViewer.Web/AGENTS.md) | Web 参考壳：只依据设计文档实现的主屏，在线试用与规范检验 |
| [Tools/](Tools/AGENTS.md) | 诊断、契约自检、代码/令牌生成与打包扫描工具 |
| [Training/](Training/AGENTS.md) | 训练数据、模型导出与数据契约 |