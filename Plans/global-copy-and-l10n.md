# 全局文案统一、令牌化与多语言就绪计划

> 规范入口：[Design/spec/copy.md](../Design/spec/copy.md)（`COPY-01`–`COPY-06`）。本计划文档记录全局文案体系的分阶段推进与验收进度；规范本身维护在 `Design/`，不在此重复定义。

## 阶段划分

### 阶段 1：规范、文案令牌资产与生成校验管线（已完成）
- 编写 `Design/spec/copy.md`，同步更新 `Design/spec/state.md`、`Design/README.md`、`Design/status.md`。
- 建立 `Design/strings/catalog.json`、`Design/strings/glossary.json`、`Design/strings/locales/zh-CN.json`（229 条令牌）。
- 实现 `Tools/generate-strings.py`（生成 `PhotoViewer/Core/Design/Strings.g.cs` 与 `PhotoViewer.Web/src/strings.g.js`，提供 `--check` 校验产物一致性、占位符签名、术语与标点/间距 lint）。
- 将 `generate-strings.py --check` 接入 `.vscode/tasks.json`（Test Web）与 `.github/workflows/web-pages.yml`。
- 实现共享运行时（`PhotoViewer/Core/Design/StringCatalog.cs`）：语言回退链与 `CjkAutoSpacingMode`（Apple 默认 `None`，Windows / Android 启动时设为 `ThinSpace` 插入 U+2009；Web 根 CSS 启用 `text-autospace: normal`）。

### 阶段 2：报错与状态提示全面迁移并修复遗留缺陷（已提交 `345a176c`）
- 建立结构化错误边界，阻断底层原始 `Exception.Message` 直接透传到 UI；统一 `StatusMessages` 三段式模板（`<问题动作>：<对象>（<可求证原因>）[，<解决方法或现状补充>]`）与 `PhotoHintText`。
- 迁移共享层全部报错/状态/原因文案：`StatusMessages.cs`、`PhotoHintText.cs`、`PhotoLoadSession.cs`、`MainViewModel.cs`、`FolderViewModel.cs`、`OpenCoordinator.cs`、`RatingService.cs`、`RatingSourceReader.cs`、`ContainerRatingStore.cs`、`XmpRatingReader.cs`、`XmpRatingSpanLocator.cs`、`{Jpeg,Heif,Tiff,Png,Webp}XmpContainerAdapter.cs`、`StorageException.cs`、`SettingsRepository.cs`、`SettingsViewModel.cs`、`SettingsViewModel.Persistence.cs`、`RatingSyncPlanner.cs`、`RatingSyncExecutor.cs`、`RatingSyncWorkspaceBuilder.cs`、`PhotoLibraryDatabase.cs`、`DinoFeatureExtractor.cs`。
- 迁移平台与 Web 报错/提示：`ApplePresentationDecoder.cs`、`AndroidStorageRefs.cs`、`AndroidRandomAccessSession.cs`、`AndroidShareService.cs`、清库确认弹窗（`MacSettingsUI.swift`、`WindowsSettingsPages.Ai.cs` 统一标题无问号、移除 `features.db` 解释行）、Web `session.js` / `rating.js` / `photo.js` / `decoder.js`。
- 验收证据：`generate-strings.py --check`（229 令牌 lint 通过）、`CoreContractCheck`（3176 PASS / 1 SKIP / 0 FAIL）、`SettingsDefaultsCheck`（ALL PASS）、Web `node --test`（385/385 PASS）、`PhotoViewer` Standard & AI 双版本构建 0 警告 0 错误。

### 阶段 3：主屏 UI 文案跨端收敛（已提交 `97fbacc4`）
- 扩充 `Design/strings/` 至 357 条令牌，新增 `menu`、`command`、`exif`、`filter`、`similarity`、`toolbar`、`analysis`、`picker` 及 `rating` / `status` 补全项。
- 共享层迁移 `PhotoMenuCatalog`、`SettingsCatalog`、`SettingsViewModel.Hotkeys`（`BuildDefaultHotkeys()` 直接投影 `SettingsCatalog.Commands`，彻底消除 17 条双份定义与 `ToggleEnhance` 空图标漂移）、`CommandTooltipText`、`FilterBarViewModel`、`SimilarityPanelViewModel`、`RatingSourcesViewModel`、`AnalysisPresenter`（统一直方图「计算中…」省略号）。
- 四端原生壳（26 个主屏文件 + 7 个验收测试）与 Web 参考壳（14 个模块 + 4 个单测）全迁至统一令牌，消除跨端重复字面量、Core↔Web 重复、`评分`/`收纳` 混用、手打空格、`iOSFilterMenu` 半角括号、`WindowsAnalysisPanel` 半角逗号、`AndroidSimilarityPanel` 反向语序与 Web `计算失败` 不一致。

### 阶段 4：设置页、工具页与诊断页收口 + 防回流门禁（已完成）
- 同步修订 `Design/spec/settings.md` 与 `Design/spec/tools.md`，扩充 `Design/strings/` 至 **500 条令牌**（新增 `settings.*`、`tools.*`、单位与相似中断令牌）。
- 共享层迁移 `DeviceCacheCapability`、`SettingsViewModel.{Layout,Hotkeys,AI}`、`ShakeClassifier`、`SimilarityPanelViewModel`（消除中文字符串前缀判断）；新建 `DiagnosticTextFormatter` 合并 DINO/CV 重复公式，重构为 8 行结构化「标签：数值」。
- 四端设置页、工具页与诊断页全面收口：macOS `MacSettingsUI.swift` / `MacToolsUI.swift` 经由 C# JSON 快照（50 项 `Labels`）消费统一令牌，移除启动弹窗日志提示句；iOS / Android / Windows 同步消除「评分」「收纳」「加载中…」「载入中…」「刚体拟合」「32×32 中心采样」、半角标点与冗余说明行。
- `Tools/generate-strings.py --check` 新增 **58 个已收口文件的硬编码中文防回流扫描**，接入 `.vscode/tasks.json` 与 CI。

### 阶段 5：多语言包接入（已完成）
- 新增完整 `en-US` 语言包与英文单复数；设置页「布局/控制」提供跟随系统、简体中文与 English，选择随统一设置文档持久化，关闭设置后立即刷新主屏。
- 文案目录、命令、筛选与设置选项按当前语言动态解析；四端刷新原生菜单与文案宽度，Web 支持 `?lang=system|zh-CN|en-US` 及演示面板语言切换。
- Apple 声明英文/简体中文区域，Android 使用语言资源目录；Windows 沿用安装包双语声明。文件选择器、分析占位与 macOS 星级同步页的遗留硬编码文案同步收口。
- 双版 `CoreContractCheck`、`SettingsDefaultsCheck`、Windows 双版类型检查、macOS/iOS/Android 标准版构建与 Web 测试通过；macOS 原生 `--pv-native-localization` 专项验证语言草稿隔离、关闭提交、主屏英文刷新与重开恢复。
