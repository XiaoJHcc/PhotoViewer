# Apple 原生行为基准与跨平台取舍

本文按三级规范体系描述主屏（不含设置窗口与工具窗口）的全部视觉与交互。三级不是三套并列标准，而是同一目标的三个来源：一级定目标，二级定精确形态，三级只回答如何用各平台原生能力达到同一形态。

## 1. 一级：我们的产品设计标准

一级标准由 `spec/`、`tokens.json` 与 `icons.json` 共同构成，是四端与 Web 主动实现的目标；二级与三级只在它的目标之下回答"精确形态"与"如何落地"。三级体系如下表：

| 层级 | 定义 | 权威载体 | 落地责任 |
|---|---|---|---|
| **一级：我们的产品设计标准** | 我们主动定义的分区结构、几何、文案、语义色、业务状态与交互规则 | [spec/](spec/00-principles.md)、[tokens.json](tokens.json)、[icons.json](icons.json) | 四端与 Web 主动实现；数值与图标以生成产物为准 |
| **二级：Apple 原生行为基准（macOS 26/27 & iOS 26/27）** | 桌面宽形态以 macOS 26/27、手机与极小布局以 iOS 26/27 的实机控件行为为精确形态基准 | 本文第 2 节；数值落 `tokens.json` | Apple 平台直接交给系统控件；非 Apple 平台与 Web 完整对齐 |
| **三级：其他平台差异与取舍** | 各平台原生控件选型、原生效果融合，以及明确排除项 | 本文第 3 节、[platforms.md](platforms.md) | 按登记口径落地；不得引入自创外观 |

**唯一数值与图标真源**：一级标准中出现的尺寸、间距、圆角、字号、颜色、动效都收敛到 [tokens.json](tokens.json)，图标语义收敛到 [icons.json](icons.json)，规则正文在 `spec/`。二级的 Apple 实机外观只决定"长成什么样"，不另立数值；三级的平台差异只决定"用哪个原生控件实现"，不改变目标形态。

> **对标链**：iOS 26/27 为移动端与极小布局标杆（Android 同步）；macOS 26/27 为桌面宽形态标杆；Web 脱离原生控件完整呈现「一级标准 + 二级基准 − 三级排除项」，Windows 以同一目标对齐。主屏控件不存在既不是 Apple 原生、也不是目标平台原生的自创外观。

---

## 2. 二级：Apple 原生行为基准（macOS 26/27 & iOS 26/27）

Apple 平台直接交由系统控件承担；非 Apple 平台（含脱离原生控件实现的 Web 参考壳）必须完整对齐本节的控件选型、尺寸、圆角、边距、图标、字号、颜色、五态交互、弹层阴影与焦点环。

### 2.1 三类表面、层序与五态

| 表面 | 用途 | 构成 | 描边 |
|---|---|---|---|
| **栏底** | 文件栏、胶片栏、控制栏、手机顶部/底部行、横屏刘海侧列、独立 EXIF 块（手机竖屏且分析栏关闭） | 高斯模糊（`shell.bar.blur.radius`，30pt）+ 深灰半透（`color.bar.overlay` × `shell.bar.overlay.opacity`） | **无外描边** |
| **边栏内叠色块** | 边栏内横排 EXIF 块（宽形态上下布局底栏；手机竖屏且分析栏开启） | 仅浅白半透叠色（`color.toolbar.exif.overlay`，约 7% 白），透出下方已有栏底，**不叠加第二层模糊** | **无边框** |
| **交互玻璃** | 按钮、筛选胶囊、相似开关、菜单、下拉、来源浮窗、星级弹窗、Tooltip、选择器 | 高斯模糊（30pt）+ 按钮白染（`color.toolbar.button.tint` × `shell.glass.button.tint.opacity`）/ 弹层深灰（`color.popup.background` × `popup.glass.web.surface.opacity`）+ **单层 135° 方向性描边** | 左上与右下亮 `color.glass.border.highlight`（#66FFFFFF），其余暗 `color.glass.border.shadow`（#40000000），线宽 `shell.glass.border.width`（1） |

- **层序**：玻璃底材 → 状态层 → 方向性描边。描边层恒位于最上层，高于悬停、按下、展开等状态层；状态层不得覆盖、替换或弱化描边。
- **三类不得互串**：栏底与边栏内叠色块均无描边；边栏内叠色块不叠加模糊，不套交互玻璃的亮方向性描边；交互玻璃按钮不套栏底的无描边口径。
- **未选中交互玻璃按钮五态完全统一**（控制栏命令圆按钮、桌面筛选独立胶囊/单胶囊、手机竖屏圆按钮、桌面相似聚类未选中态）：
  - 常态：白染玻璃 + 方向性亮描边 + 主文字色；
  - 悬停：保持方向性玻璃亮描边不变，在**完整控件形状**（整圆或整胶囊）内叠 `color.menu.item.hover`（10% 白）；
  - 按下：同样保持描边不变，叠 `color.menu.item.pressed`（20% 白）；
  - 禁用：不换底色、不换描边、不改尺寸，只把内容降到 `color.toolbar.disabled.content.alpha`（0.42）；原生控件可用系统禁用外观，但须仍清楚可辨；
  - 焦点：2pt `color.focus.ring` 内缩焦点环，见 2.7，不改变控件形状。
  - 弹出菜单/下拉展开期间入口取按下态（20% 白），关闭后清除；任何状态都不得把方向性玻璃亮描边替换成暗灰描边，也不得叠加第二块底板。

### 2.2 桌面筛选下拉（macOS `NSPopUpButton`）

- **控件选型**：macOS 顶栏三枚独立 28pt `NSPopUpButton`（`PullsDown = true`，白染玻璃胶囊）；列布局为 90×44 双行单胶囊；顶栏极端窄宽回退为 28pt 单行胶囊。
- **宽度冻结**：排序与方向按钮按当前候选集最长文案冻结宽度，最小 68pt；切换选项只换文案，不改变按钮宽，避免入口横向抖动。星级按钮按条件与张数自然宽。
- **下拉尖角**：右侧垂直居中，尖角恒右对齐于 `dropdown.chevron.rightInset`（10pt），字号 `dropdown.chevron.size`（9pt；Fluent 9pt 实测墨迹 7.2×3.9pt，对齐 macOS 26/27 `NSPopUpButton` 实测 7.0–7.5×4.0–4.5pt），与左侧文字/张数区间距 `filter.capsule.chevronGap`（7pt），色 `color.dropdown.chevron`；总右预留 7 + 9 + 10 = 26pt，精确对齐 macOS `FilterButtonArrowSpace` 26pt。
- **同一几何贯穿三处入口**：左栏 90×44 双行单胶囊、顶栏 28pt 三枚独立胶囊、顶栏窄宽回退单行胶囊，均使用同一尖角尺寸与右内缩，不因入口形态改变。
- 排序/方向按钮宽度冻结后，菜单展开、条件切换与条件张数变化只改文案，不推动相邻按钮与相似聚类开关。

### 2.3 强调蓝玻璃激活态

- **适用**：桌面相似聚类开关勾选态、手机形态筛选入口激活态。
- **统一 fill + ring**：激活时同时切换半透系统蓝填充与系统蓝亮描边，二者不得只取其一：
  - 填充：`color.filter.toggle.checked.background`（#7A0A84FF）/ `color.filter.active.background`（#800A84FF），保留背景模糊、透出后方画面；
  - 描边：`color.filter.toggle.checked.border` / `color.filter.active.border`（#8064B5FF），仍为单层方向性描边并位于状态层之上；
  - 文字：`color.filter.toggle.checked.foreground`（纯白）。
- **悬停 / 按下**：取系统蓝自身加深与描边提亮——`color.filter.toggle.checked.hover.background` / `.hover.border`、`color.filter.active.hover.background` / `.hover.border`；按下取 `.pressed.background` 并保持提亮描边。不得叠白色状态层，任何状态不得让文字回落到黑色。
- 手机形态筛选入口激活时同时切换为激活筛选图标；相似聚类开关的勾选态与面板可见性一致。

### 2.4 多段合体玻璃胶囊

- **适用**：手机/iPad 筛选 + 更多合体、上一张/下一张合体、手机可选命令合体。
- **外框一层**承载玻璃底材与最上层方向性描边，段间不画分隔线。
- **段内状态层**：每段悬停、按下、展开态（以及合体筛选激活态）按 `shell.glass.state.inset`（4pt）**同心内缩并取全圆角**：44×44 段形成 36×36 正圆，48×44 段形成 37×36 胶囊，对齐 iOS `PointerRect.Inset(4,4)`。状态填充取 `color.menu.item.hover` / `.pressed`；激活段取系统蓝玻璃填充，不改变外框描边层。
- 合体整体尺寸不因单段状态改变；段间命中区不重叠、不缩小。

### 2.5 评分槽位与胶片卡片

- **评分槽位**（展开态 36×44、来源浮窗 30×30、纯星级弹窗 28–44）：悬停与按下在槽位内画**内切正圆**（直径取槽位短边），不越出槽位。槽位在玻璃胶囊或浮窗内时取 `color.menu.item.hover` / `.pressed`；直接排在无胶囊栏位上时取 `color.toolbar.rating.hover.background`（#333333）/ `color.toolbar.rating.pressed.background`（#3A3A3A）。
- **胶片卡片与卡内星级无悬停外观**：与 macOS `MacThumbnailItem` 一致，卡片整卡不因指针悬停改变底材或描边；卡内星级不画悬停正圆。当前项只由当前项描边表达。
- 触屏点星行只选卡、不写值；卡片长按或辅助点按打开星级弹窗（RATING-07）。
- 展开态评分胶囊的六个槽位方向固定（行布局 0→5、列布局 5→0），槽位几何不随星数或状态变化。

### 2.6 弹出菜单与浮层

#### 2.6.1 静态柔和阴影

- 全部玻璃弹层——桌面菜单与下拉、手机菜单、星级来源浮窗、纯星级弹窗、Tooltip、打开选择器——统一配**静态柔和阴影**：`popup.shadow.offsetY`（8pt）+ `popup.shadow.blur`（24pt）+ `color.popup.shadow`（#73000000）。
- 阴影只作用于弹层外缘，不参与布局、命中区与相邻元素落位；不得因展开/收起播放阴影过渡动画（该动效已排除，见第 3 节）。
- 同一弹层的玻璃底材、方向性描边与阴影三者共用外框圆角，不出现阴影先于圆角出现或描边盖住阴影的错位。

#### 2.6.2 桌面菜单（macOS 26/27 `NSMenu`）

- 外框圆角 12pt（`popup.glass.web.cornerRadius`），上下内边距 `menu.desktop.paddingY`（5pt），左右内边距 12pt（由行内边距 `menu.item.paddingX` 承担），最小宽 `menu.minWidth`（136pt）。
- 行高 `menu.item.height`（24pt），正文 `menu.item.fontSize`（13pt）、字重 `menu.desktop.fontWeight`（500），常态文字与图标色 `color.menu.desktop.foreground`（约 85% 白）。
- 状态层左右内缩 `menu.web.item.inset`（5pt）、圆角 `menu.web.item.cornerRadius`（7pt，与外框圆角 12pt 同心）；悬停与键盘聚焦取 `color.menu.desktop.hover`（系统强调蓝），按下取 `color.menu.desktop.pressed`（加深系统蓝），高亮行的文字、图标、勾选与张数提至纯白 `color.text.primary`。
- 组间分隔线：`color.menu.separator`（15% 白）、厚度 `menu.separator.thickness`（1pt）、上下留白 `menu.separator.paddingY`（5pt，分隔线总高 11pt）、左右内缩 `menu.desktop.separator.inset`（16pt）；组内不画线。
- 勾选列宽 `menu.desktop.check.size`（13pt）、字号 `menu.desktop.check.fontSize`（10pt），含勾选列时左内边距 `menu.desktop.check.inset`（8pt），勾选列与图标列间距 `menu.desktop.check.gap`（3pt）；命令图标列宽 `menu.desktop.icon.size`（15pt）、字号 `menu.desktop.icon.fontSize`（11pt），与文本间距 `menu.desktop.icon.gap`（5pt）。
- 玻璃表面取 `color.popup.background` × `popup.glass.web.surface.opacity`（0.68），配单层方向性玻璃描边与 2.6.1 的静态柔和阴影。
- 禁用项同步把标签、图标与条件张数降至 `color.menu.foreground.disabled`（白 40%）；禁用项不画状态层、不接收指针聚焦。

#### 2.6.3 手机菜单（iOS 26/27 `UIMenu`）

- 外框：宽 `menu.mobile.width`（248pt）、圆角 `menu.mobile.cornerRadius`（26pt）、面板内边距 `menu.mobile.padding`（8pt）。
- 顶部排序网格：3 列 `UIMenuElementSize.Medium`，单项高 `menu.mobile.sort.height`（56pt）、圆角 `menu.mobile.sort.cornerRadius`（18pt）、列间距 `menu.mobile.sort.gap`（4pt）、图标 16pt（`menu.mobile.icon.fontSize`）与标签纵向间距 `menu.mobile.sort.iconGap`（3pt）、标签 `menu.mobile.sort.fontSize`（12pt）；网格下方留白 `menu.mobile.sort.marginBottom`（4pt）。
- 排序网格选中态取 `color.menu.sort.selected`（20% 白），清晰高于未选中悬停；选中项悬停 `color.menu.sort.selected.hover`（25% 白）、按下 `color.menu.sort.selected.pressed`（30% 白），逐级递进。未选中项的悬停/按下取 `color.menu.item.hover/pressed`。
- 列表行高 `menu.mobile.row.height`（40pt），正文 `menu.mobile.row.fontSize`（15pt），左右内边距 `menu.mobile.row.paddingX`（10pt），行尾条件张数 `menu.mobile.count.fontSize`（14pt）、右对齐并弱化。
- 行状态层为整行胶囊高亮，圆角取行高一半；分组间 1pt 分隔线（`color.menu.separator`、`menu.separator.thickness` 1pt），上下留白 `menu.mobile.separator.paddingY`（6pt），左右内缩 `menu.separator.inset`（12pt）。
- 图标槽 `menu.mobile.icon.size`（20pt）；禁用项同样把标签、图标与张数降到 `color.menu.foreground.disabled`，不画状态层。

#### 2.6.4 其他玻璃弹层

- **Tooltip**：圆角 `tooltip.cornerRadius`（8pt）、内边距 5×9、字号 12pt，深色紧凑玻璃，配同一静态阴影，不挡指针。
- **星级来源浮窗**：桌面圆角 `popup.ratingSources.cornerRadius`（20pt）、手机条目浮窗圆角 `rating.popup.cornerRadius`（24pt）；分隔线、12% 白圆角 4 标签药丸与 30×30 星槽按 RATING-04，星槽悬停/按下画内切正圆；配同一静态阴影，不绘制 `NSPopover` 箭头。
- **纯星级弹窗**：全胶囊外框，槽位 28–44、星 24 / 叉 18，点外关闭并透传；配同一静态阴影。
- **打开选择器**：圆角 14pt、同套玻璃按钮与列表五态、可访问键盘导航；配同一静态阴影。
- **筛选下拉**：以入口宽为最小宽，与入口左缘对齐；桌面间隔 `dropdown.anchorGap`（3pt），手机形态间隔 `shell.glass.group.gap`（8pt）；桌面几何同 2.6.2，手机几何同 2.6.3。

### 2.7 键盘焦点环

- 全主屏可聚焦控件统一采用 2pt `color.focus.ring`（#0A84FF）**内缩焦点环**：环宽 `input.focus.ring.width`（2pt），向内收 `outline-offset: -2px`，不改变控件几何。
- 焦点环不得被任何 `overflow: hidden` 容器（合体胶囊、滚动列表、菜单面板、浮窗）裁切；容器内控件取内缩环，必要时由容器让出环宽。
- 鼠标点击不留下常驻焦点环；只有键盘焦点（`:focus-visible` / 平台键盘焦点）显示。
- 焦点环与禁用态互斥：禁用项不显示焦点环。

### 2.8 主屏分区逐项对照

| 区域 / 控件 | 一级：产品设计标准 | 二级：Apple 原生基准（非 Apple / Web 须对齐） | 三级：其他平台差异与取舍 |
|---|---|---|---|
| **栏位底材与分隔线** | 分区几何、显隐规则、工具区合并条件与 1pt 唯一外边界线（SHELL-01/12）；栏底色 `color.bar.overlay` × `shell.bar.overlay.opacity`、模糊 `shell.bar.blur.radius`（30） | macOS `NSView.backgroundFilters` 窗口内高斯模糊 + 深灰色层；iOS `SystemMaterialDark` 深色模糊（栏底不含外描边） | Web 用 CSS `backdrop-filter: blur(30px)` + 半透深灰色层（无描边）；不做系统 vibrancy 采样曲线 |
| **窗口标题栏与交通灯** | 悬停热区（50）、标题栏高（32）、行窄宽常驻回退、列布局顶部让位 `shell.filter.leadingInset`（42）（SHELL-02） | macOS `NSWindow` 全尺寸内容视图、`NSVisualEffectView(Titlebar)` 材质、系统交通灯位置与双击偏好 | Web 无窗口装饰/标题栏/交通灯/双击；仅 `platform=mac` 复现交通灯让位几何 |
| **桌面顶栏筛选与左栏双行胶囊** | 行布局三枚独立 28pt 胶囊（排序/方向/星级+张数）、窄宽 28pt 单行回退、列布局 90×44 双行胶囊；排序/方向按候选集最长文案冻结宽（最小 68pt）；下拉尖角 `dropdown.chevron.size`（9）、`dropdown.chevron.rightInset`（10）、`filter.capsule.chevronGap`（7），总右预留 26pt 且恒右对齐；菜单结构（快捷区 + 分隔线 + 多选区）与条件张数（FILTER-01/03/04/07/08） | macOS `MacGlassEffectView`（白染全胶囊，圆角 14 / 22）+ `NSPopUpButton` 下拉箭头与展开高亮；整枚独立胶囊响应悬停、按下与菜单展开态 | Web 用简化玻璃胶囊 + `common.chevronDown` 箭头 + DOM 玻璃菜单；不做玻璃高光/折射/按压形变/相邻融合 |
| **手机 / 极小布局筛选与更多入口** | 竖屏顶行左右两枚 44×44 圆按钮（筛选/更多）；横屏刘海侧 88×44 合体胶囊；仅用图标表达（SHELL-08/09、FILTER-07） | iOS 26/27 `UIGlassEffect` 胶囊；有激活星级筛选时筛选入口呈系统强调色玻璃态（fill + ring）+ 对应筛选图标；合体分段高亮按 4pt 同心内缩为圆/胶囊（`PointerRect.Inset(4,4)`） | Web 极小布局（`<600` 或 `layout=phone`）完整切换为 iOS 形态与强调态；不做折射与触摸放大弹跳 |
| **AI 相似聚类开关** | 仅桌面 AI 版；行布局高 28、内边距 `filter.toggle.paddingX`（10）、列布局 90×44，位于筛选组末位隔 `shell.glass.group.gap`（8），字号 `filter.toggle.fontSize`（12）（FILTER-06） | macOS `MacGlassEffectView` + `NSButton(PushOnPushOff, Capsule)`：未勾选为白染玻璃胶囊 + 清晰主文字；勾选后为**半透明系统蓝强调玻璃**（透出后方模糊画面）+ 系统蓝亮描边 + 纯白文字；悬停与按下平滑叠态 | Web 同步半透系统蓝玻璃激活态、亮描边与悬停/按下反馈；不做折射与按压弹跳 |
| **控制栏命令圆按钮与手机合体** | 44×44 方形命中、间距 8、字形 18（评分快捷星叠 9pt 数字）；手机可选命令 0–3 段合体、上下张 2 段合体（TOOLBAR-04、SHELL-08/09） | macOS `MacGlassEffectView` + `ToolbarButton(Circle, ShowsBorderOnlyWhileMouseInside)`：悬停与按下整圆高亮且方向性描边不变；iOS 手机合体段按 4pt 内缩圆/胶囊高亮；禁用保持胶囊底材、仅内容降透明；可见焦点环 | Web 独立圆按钮整圆悬停/按下（保留方向性描边，只叠状态层），合体分段 4pt 内缩圆角/圆高亮；不做按压放大/玻璃融合 |
| **控制栏评分控件与星级弹窗** | 展开态 6×36 槽 + 两端 4pt = 224×44 胶囊（横 0→5 / 竖 5→0），字形 16/12；冲突 0 号换红三角；手机可用主轴 <224 切紧凑态（5 星或三角+5 星均匀叠压，最短 64）并朝主图内侧弹出纯星级玻璃胶囊（RATING-07、TOOLBAR-03） | macOS 展开态每槽 `ToolbarButton(Circle)` 悬停/按下画 36×36 内切正圆；iOS 紧凑态星簇上层压暗下层叠压，点击/拖动打开纯星级大胶囊（槽 28–44、星 24 / 叉 18，圆形 hover，点外关闭并透传） | Web 宽形态恒展开态、手机形态完整实现紧凑星簇与纯星级胶囊弹窗（含点击与拖拽选星）；不做按压放大、触感与入场弹簧 |
| **EXIF 摘要块** | 横排项 52×44（块内边距 6、项距 2、圆角 12），标签 10pt 次级色 + 值 12pt 加粗主色；竖排取无衬底透明变体（宽 44、项高 36、内边距 0）；整块点击进 EXIF 详情，桌面悬停出 `标签 · 值`（TOOLBAR-05/06） | 独立浮于照片上（手机竖屏且分析栏关闭）复用栏底 `SystemMaterialDark`（无边框、r12）；落在边栏内（宽形态行布局、手机竖屏开启分析栏）五端统一仅叠 `color.toolbar.exif.overlay` 浅白半透（无额外模糊、无边框、r12）；竖排完全透明无衬底 | Web 独立态同 `.pv-substrate` 栏底配方（无边框），边栏内态仅叠 `color.toolbar.exif.overlay`（无 `backdrop-filter`、无边框），与交互玻璃按钮形成清晰层级；无额外取舍 |
| **桌面上下文菜单与筛选下拉** | 项集合、组序、勾选语义、快捷区/多选区、条件张数与未就绪流光、键盘导航与全局快捷键抑制（MENU-01–07、FILTER-08） | macOS 26/27 液态玻璃 `NSMenu`：12pt 外圆角、5pt 上下内边距、24pt 行高、12pt 左右内边距、13pt 正文、约 85% 白常态文字、状态层内缩 5pt 圆角 7pt（系统强调蓝悬停/聚焦 + 纯白前景，按下加深）、左侧勾选列（内缩 8 / 列宽 13 / 间距 3）+ 图标列（15 / 5）、15% 白 1pt 分隔线（上下 5pt / 左右内缩 16pt）、右侧弱化数字徽标、最小宽 136pt、玻璃表面不透明度 0.68；配静态柔和阴影 | Web 用简化玻璃面板完整复现 macOS 菜单几何、行高、字号、圆角、状态层、分隔线与静态阴影；禁用项标签/图标/张数同步降色；不做折射与展开/收起阴影动效 |
| **手机 / 极小布局玻璃菜单** | 手机筛选菜单（3 排序 + 9 扁平星级 + 2 方向）与「更多」主图菜单（含手机 EXIF 开关）（FILTER-03/08、MENU-01/08） | iOS 26/27 `UIMenu`：248 宽、26pt 圆角、8pt 内边距、顶部 3 列横向排序网格（高 56、圆角 18、图标 16pt / 间距 3pt / 12pt 字、选中 20% 白且悬停/按下 25%/30%）、40pt 行高、15pt 正文、10pt 左右内边距、14pt 行尾张数、整行胶囊高亮、1pt 分隔线（上下 6pt）；配静态柔和阴影 | Web 手机形态完整复现 iOS 3 列排序网格与大圆角触控玻璃菜单及静态阴影；不做折射、二级菜单缩放与触感 |
| **星级来源浮窗** | 冲突来源逐条纵向列出（文件名中间省略 + 类型标签 + 状态 + 30×30 星排）；非冲突卡片单条（文件名 + `MM-dd HH:mm`）；朝主图内侧展开、距窗口安全区 `edgeMargin`（8）；仅写入成功且冲突解除才关闭（RATING-04） | macOS `NSPopover` 大圆角玻璃面板（20；iOS 手机条目浮窗为 24）、15% 白细分隔线、12% 白圆角 4 标签药丸、30×30 圆形星悬停/按下；点外关闭并支持 Esc；配静态柔和阴影 | Web 用简化玻璃浮窗对齐 20pt（桌面）/ 24pt（手机）圆角、8pt 贴边留白、分隔线、标签底、圆形星悬停与静态阴影；不绘制 `NSPopover` 箭头 |
| **胶片栏、卡片与顶部渐糊** | 定位与选中分离、350ms 三次缓出、大/小两档卡片几何与内容、当前项蓝边、抖动标、鼠标/触控星级分流；宽形态列布局列表顶部渐糊（FILM-01–07） | macOS 卡片与卡内星**无悬停外观**、无卡片右键菜单；列布局顶缘 4pt 半径 / 40pt 过渡渐糊，滚动条顶缘从筛选带以下起排；iOS 小档卡片星级角标带 60% 黑胶囊底衬 | Web 完整对齐无卡片悬停、列布局顶缘渐糊与滚动条退让、手机小档黑底胶囊角标；自绘 overlay 悬浮滚动条对齐系统细条观感 |
| **分析栏、相似面板、导航图、提示条** | 瓦片等边与单层圆角、细节预览绿框与双击 100%、共享准星、相似面板三态/动作/进度、导航图拖动、4s 非模态提示条、500ms 延迟「计算中…」药丸、空态提示（ANALYSIS / SIM / IMAGE / STATE） | macOS 均以产品自绘视图实现：细节瓦片悬停叠 1pt 绿边、动作按钮 90×28 实色悬停、计算中药丸 `#212121 @ 85%` 11pt 圆角、提示条 `#222222 @ 94%` 6pt 圆角且层序高于浮窗 | Web 完全一致实现，无额外取舍；手机主图触屏长按取 `input.longPress.delay`（500ms）呼出主图菜单 |
| **悬停提示（Tooltip）** | 命令 `名称（主 / 次）`、EXIF `标签 · 值`、卡片完整名与拍摄时间、延迟 400ms / 连续 100ms（TOOLBAR-04/05） | macOS 深色紧凑圆角玻璃提示条（8pt 圆角、5×9 对称内边距、12pt 字号、不挡指针、布局变化时自动收起）；配静态柔和阴影 | Web 用简化玻璃 DOM 提示层替代浏览器原生 `title`，对齐 macOS 紧凑圆角、对称内边距与静态阴影 |
| **键盘焦点环与滚动条** | 视觉顺序焦点流、Enter/Space 触发、菜单与输入态守卫；胶片栏与控制栏溢出滚动（TOOLBAR-11、INPUT-01、FILM-04、TOOLBAR-08） | macOS 键盘焦点可见蓝色系统焦点环（2pt、内缩、不裁切，鼠标点击不常驻）；`NSScrollerStyle.Overlay` 细悬浮滚动条与静止自动淡出 | Web 用 `:focus-visible` 绘制 2pt `color.focus.ring`（#0A84FF）内缩焦点环（`outline-offset: -2px`，合体段与滚动列表向内缩防裁切）；胶片栏与控制栏自绘悬浮细滚动条，菜单/相似列表/选择器对齐同色细条 |
| **打开选择器** | 打开文件/文件夹、取消、单图模式与刷新语义（OPEN-01–09） | macOS `NSOpenPanel` / iOS `UIDocumentPicker` 系统模态选择器 | Web 无系统选择器，以应用内合成玻璃面板实现（14pt 圆角、同套玻璃按钮与列表五态、可访问键盘导航、静态柔和阴影）；不实现系统文件树 |

---

## 3. 三级：其他平台差异与取舍

### 3.1 明确排除项与替代标准

以下项目不要求非 Apple 平台逐项复刻，统一按表内替代口径落地：

| 取舍项 | 原因 | 替代标准 |
|---|---|---|
| **SF Symbols 字形资产** | Apple 版权与系统绑定 | Windows / Android / Web 统一使用 [icons.json](icons.json) 映射的 Fluent UI System Icons 归一字体与光学对齐规则（ICON-02/03） |
| **Web 玻璃高光、玻璃折射与触摸动效** | 浏览器无原生液态玻璃合成管线，动态高光、折射与物理弹簧融合复杂度高 | Web 统一以**高斯模糊 + 半透色层 + 单层 135° 方向性描边**视觉简化；不做动态玻璃高光、透镜折射、按压放大/拉伸弹跳与相邻玻璃液态融合 |
| **Web 浏览器窗口装饰与系统探测** | 浏览器标签页无原生窗口标题栏、交通灯、拖动区、标题栏双击、系统圆角探针与硬件触感 | 仅在 `?platform=mac` 配置档复现交通灯让位几何；安全区仅读 `env(safe-area-inset-*)`；不做假窗口按钮与假触感 |
| **Web 原生 `NSPopover` 箭头与系统文件树** | 浏览器无 `NSPopover` 与 `NSOpenPanel` | 星级来源浮窗用无箭头的简化玻璃圆角面板（保持与入口间距、圆角与静态阴影对标）；打开选择器用应用内合成玻璃面板，材质与交互对齐同一控件体系 |
| **Web 移动端系统分享（MENU-09）** | 浏览器无系统分享表与原生二级菜单容器 | 不实现分享项与二级菜单；其余菜单项、顺序、勾选与键盘语义保持一致 |
| **Android 个别系统能力** | 平台无公开等效接口或低 API 限制 | 无相邻玻璃融合、无系统滚动边缘模糊、API 分级降级（详见 [platforms.md](platforms.md)） |

### 3.2 Web 的精确边界

Web 在视觉与交互细节上只排除以下六类：① 玻璃高光；② 玻璃折射；③ 触摸动效（按压放大、弹跳、相邻玻璃融合）；④ 窗口装饰与系统探测；⑤ `NSPopover` 箭头；⑥ 系统文件树与移动端系统分享（MENU-09）。图标资产按 `icons.json` 统一映射，不在此列。除此之外的所有视觉与交互细节全部完整对标，包括但不限于：三类表面与描边层序、未选中交互玻璃按钮五态、强调蓝玻璃 fill + ring、合体段 4pt 同心内缩、评分槽位内切正圆、桌面/手机菜单几何与状态层级、弹层静态柔和阴影、焦点环、滚动条、菜单键盘导航与快捷键守卫。Web 的差异只用于检验规范能否独立约束实现，不构成第二套标准。

### 3.3 各平台原生备选与融合

- **macOS / iOS**：直接使用 AppKit / UIKit 系统控件，保留系统材质、状态外观、焦点环与菜单语义；本文二级只描述系统控件已提供的目标形态，不要求 Apple 平台重复自绘。
- **Windows**：以 WinUI 3 原生亚克力与系统菜单承载同一形态；主屏交互玻璃控件（筛选胶囊、相似聚类开关、控制栏命令圆钮与星级胶囊）共享常态白染填充（`color.toolbar.button.tint` × `shell.glass.button.tint.opacity@windows`）、135° 方向性玻璃描边与叠加状态层色阶，保留系统焦点视觉（SHELL-12@win、TOOLBAR-10@win）。
- **Android**：以 Material 3 控件、真实锚点与 Glass 玻璃层融合同一形态；API 33+ 使用完整 G2 形状、折射、高光与弹簧，API 31/32 与 24–30 按已登记版本分级降级；相邻玻璃融合不提供，不引入第二套自创外观（TOOLBAR-10@android、SHELL-12@android）。
- **Web**：以纯 CSS 高斯模糊、半透色层与单层方向性描边复现二级形态，只按 3.2 的六类边界简化；不使用浏览器原生菜单，不模拟平台系统能力。

### 3.4 登记与落地

平台差异统一登记在 [platforms.md](platforms.md)（`<ID>@<平台>`）；未登记的偏离一律记为 [status.md](status.md) 的缺口。实现与本文冲突时，以 [spec/](spec/00-principles.md) 与 [tokens.json](tokens.json) 为准，并回到本文修正二级描述或登记三级取舍，不在代码里悄悄偏离。
