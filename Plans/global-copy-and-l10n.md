# 全局文案统一、令牌化与多语言就绪计划

> 规范入口：[Design/spec/copy.md](../Design/spec/copy.md)（`COPY-01`–`COPY-06`）。本计划文档记录全局文案体系的分阶段推进与验收进度；规范本身维护在 `Design/`，不在此重复定义。

## 阶段划分

### 阶段 1：规范、文案令牌资产与生成校验管线（已完成）
- 编写 `Design/spec/copy.md`，同步更新 `Design/spec/state.md`、`Design/README.md`、`Design/status.md`。
- 建立 `Design/strings/catalog.json`、`Design/strings/glossary.json`、`Design/strings/locales/zh-CN.json`（229 条令牌）。
- 实现 `Tools/generate-strings.py`（生成 `PhotoViewer/Core/Design/Strings.g.cs` 与 `PhotoViewer.Web/src/strings.g.js`，提供 `--check` 校验产物一致性、占位符签名、术语与标点/间距 lint）。
- 将 `generate-strings.py --check` 接入 `.vscode/tasks.json`（Test Web）与 `.github/workflows/web-pages.yml`。
- 实现共享运行时（`PhotoViewer/Core/Design/StringCatalog.cs`）：语言回退链与 `CjkAutoSpacingMode`（Apple 默认 `None`，Windows / Android 启动时设为 `ThinSpace` 插入 U+2009；Web 根 CSS 启用 `text-autospace: normal`）。

### 阶段 2：报错与状态提示全面迁移并修复遗留缺陷（已完成，待作者验收后提交）
- 建立结构化错误边界，阻断底层原始 `Exception.Message` 直接透传到 UI；统一 `StatusMessages` 三段式模板（`<问题动作>：<对象>（<可求证原因>）[，<解决方法或现状补充>]`）与 `PhotoHintText`。
- 迁移共享层全部报错/状态/原因文案：`StatusMessages.cs`、`PhotoHintText.cs`、`PhotoLoadSession.cs`、`MainViewModel.cs`、`FolderViewModel.cs`、`OpenCoordinator.cs`、`RatingService.cs`、`RatingSourceReader.cs`、`ContainerRatingStore.cs`、`XmpRatingReader.cs`、`XmpRatingSpanLocator.cs`、`{Jpeg,Heif,Tiff,Png,Webp}XmpContainerAdapter.cs`、`StorageException.cs`、`SettingsRepository.cs`、`SettingsViewModel.cs`、`SettingsViewModel.Persistence.cs`、`RatingSyncPlanner.cs`、`RatingSyncExecutor.cs`、`RatingSyncWorkspaceBuilder.cs`、`PhotoLibraryDatabase.cs`、`DinoFeatureExtractor.cs`。
- 迁移平台与 Web 报错/提示：`ApplePresentationDecoder.cs`、`AndroidStorageRefs.cs`、`AndroidRandomAccessSession.cs`、`AndroidShareService.cs`、清库确认弹窗（`MacSettingsUI.swift`、`WindowsSettingsPages.Ai.cs` 统一标题无问号、移除 `features.db` 解释行）、Web `session.js` / `rating.js` / `photo.js` / `decoder.js`。
- 验收证据：`generate-strings.py --check`（229 令牌 lint 通过）、`CoreContractCheck`（3176 PASS / 1 SKIP / 0 FAIL）、`SettingsDefaultsCheck`（ALL PASS）、Web `node --test`（385/385 PASS）、`PhotoViewer` Standard & AI 双版本构建 0 警告 0 错误。

### 阶段 3：主屏 UI 文案跨端收敛（待后续执行）
- 迁移菜单（`PhotoMenuCatalog`）、筛选条（`FilterBarViewModel`）、胶片栏、控制栏、分析栏、相似面板空态、星级弹窗及计数/星级格式器到 `Strings`，消除四端与 Web 重复字面量以及 `SettingsCatalog` / `SettingsViewModel.Hotkeys` 双份命令定义。

### 阶段 4：设置页、工具页与诊断页收口（待后续执行）
- 迁移四端设置页（含 `MacSettingsUI.swift` 通过 JSON 快照消费）、工具页与诊断页（重构多行公式拼接为结构化键值项，淘汰 `收纳` 等非规范词）。
- 在 `generate-strings.py --check` 中为已迁移目录开启硬编码中文防回流检查。

### 阶段 5：多语言包接入（未来按需启动）
- 新增 `Design/strings/locales/en-US.json`、语言设置项与少量 OS 启动前元数据（`InfoPlist.strings` / `strings.xml` / `Resources.resw`），并在四端与 Web 验证长文案布局测量。
