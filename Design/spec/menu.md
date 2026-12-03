# 上下文菜单（MENU）

**意图**：不离开观片位置就能切换栏位与雾天增强、进入工具与设置；菜单只复用已有命令与共享状态，不引入第二份状态，也不改变当前照片与列表位置。

数值令牌：原生菜单的几何由平台控件决定；Web 自绘菜单沿用 `popup.*`、`menu.*` 的通用基线；Android 主屏菜单按 MENU-03 取 Android 菜单几何与玻璃令牌。平台实现与差异见 [platforms.md](../platforms.md#menu)，验收状态见 [status.md](../status.md#menu)。

## MENU-01 主图菜单的项、顺序与分组 · 必须

主图菜单（桌面右键、触屏长按）是窗口级入口。四组按固定顺序排列，组间分隔，组内不重排；项集合不随照片与筛选增删，形态差异只有下表标注的手机形态 EXIF 项与 platforms.md 已登记的条目。

| 组 | 项 | 类型 | 执行 |
|---|---|---|---|
| 打开 | 打开文件… | 命令 | 选择单张照片（[open](open.md)）；触屏平台无此项 |
| | 打开文件夹… | 命令 | 选择目录并载入（[open](open.md)） |
| | 分享 | 命令 / 二级菜单 | 分享当前照片原文件或转换 JPG（MENU-09）；仅移动端出现 |
| 栏位 | 胶片栏 | 勾选 | 文件栏显隐（[shell](shell.md)） |
| | 相似聚类 | 勾选 | 相似聚类面板显隐（[similarity](similarity.md)）；仅移动端宽形态 AI 版出现，胶片栏隐藏时置灰并保留勾选态 |
| | 分析栏 | 勾选 | 分析栏显隐（[analysis](analysis.md)） |
| | 控制栏 | 勾选 | 控制栏显隐（[shell](shell.md)） |
| | EXIF | 勾选 | 手机形态 EXIF 显隐（[shell](shell.md)）；只有手机形态出现 |
| 预览 | 雾天增强 | 勾选 | 雾天增强会话开关（[image](image.md)） |
| 窗口 | 工具… | 命令 | 打开工具窗口（[tools](tools.md)） |
| | 设置… | 命令 | 打开设置（[settings](settings.md)） |

- 只有手机形态在栏位组末尾多一项「EXIF」，用于控制手机形态的 EXIF 块（SHELL-08、SHELL-09），与栏位开关一样持久化（SHELL-04）；宽形态、桌面菜单与 macOS 系统菜单不含此项，宽形态控制栏的 EXIF 块仍只随 EXIF 显示项出现（TOOLBAR-05）。
- 只有移动端宽形态 AI 版在「胶片栏」下一行包含「相似聚类」勾选项（桌面端仍由筛选条末位开关承担，手机形态无相似面板）；桌面端不重复放置相似聚类开关、布局模式、全屏与缩放命令。
- 不提供重命名、删除、移动到废纸篓等破坏性项。
- macOS 另在系统菜单栏提供应用、文件、显示、工具、操作五个菜单，菜单构成、项集合与入口见 [platforms.md](../platforms.md#menu)（MENU-01@mac）；动作与快捷键仍走同一共享命令入口。
- 触屏没有「打开文件…」项，其余项与顺序四端相同（手机形态按上表多一项「EXIF」）；见 platforms.md（OPEN-01@ios、OPEN-01@android）。

## MENU-02 勾选与执行语义 · 必须

- 每次弹出按当前共享状态重建勾选（栏位显隐取布局状态，雾天增强取当前会话开关），不沿用上一次的勾选结果。
- 菜单展开期间状态被快捷键、设置回写等改动时不追改已显示的勾选；下一次弹出即为最新，不缓存。
- 选择即关闭菜单，动作与按钮、快捷键走同一命令入口；改星、写回、定位、布局重排只发生一次。
- 菜单动作不改变当前照片、不发起列表定位、不打断在途缩放与加载（[film](film.md) FILM-01）。
- 栏位显隐的持久化随 [shell](shell.md)；雾天增强为会话态，不写入设置，重启后回到关闭。

## MENU-03 弹出、命中与收回 · 必须

- 触发：桌面在主图区右键；触屏长按只在主图区弹主图菜单。原生视图层级把窗口级菜单继承到其他分区时可以接受（桌面无卡片菜单），但触屏长按卡片必须打开星级弹窗（MENU-05、RATING-07），不得弹主图菜单。
- 不触发：左键单击与双击、捏合、已开始滚动的滚轮；长按起手后移动超过拖动阈值转为平移，不弹菜单。
- 位置：以触点为锚（桌面为指针，触屏为手指），整体夹在窗口内，触屏夹在屏幕安全区内，边缘不小于一个原生弹层边距；可用高度不足时菜单内部滚动，不裁掉任何项。
- 收回：选择项、点击菜单外、Esc、触屏返回键均关闭菜单；窗口内弹层（Android 玻璃菜单等）点击菜单外在关闭菜单的同时将该次点击透传给下方控件（点按菜单自身入口只关闭、不重复打开）；使用系统原生菜单控件的平台由系统托管外部点击行为（见 `platforms.md`）。
- 菜单已展开时不叠加弹出第二个菜单；拖入文件、切换栏位导致主图区重建时先关闭菜单。
- 菜单展开期间暂停照片全局快捷键（与文本输入、录制控件同一守卫，[input](input.md) INPUT-01），关闭后恢复；菜单内部的方向键、回车、Esc 由菜单消费。
- **应当**：使用平台原生菜单控件；自绘实现须登记为平台差异，并同样满足本条的定位、勾选与键盘要求（MENU-03@android、MENU-03@web）。
- 自绘桌面菜单共同几何（对标 macOS 26/27 `NSMenu`）：外框圆角 `popup.glass.web.cornerRadius`（12）、上下内边距 `menu.desktop.paddingY`（5）、最小宽 `menu.minWidth`（136）；项高 `menu.item.height`（24）、左右内边距 `menu.item.paddingX`（12，含勾选列时左内边距取 `menu.desktop.check.inset` 8）、字号 `menu.item.fontSize`（13）、字重 `menu.desktop.fontWeight`（500）、常态前景 `color.menu.desktop.foreground`（约 85% 白）；状态层左右内缩 `menu.web.item.inset`（5）、圆角 `menu.web.item.cornerRadius`（7，与外圆角 12 同心），悬停/键盘聚焦取 `color.menu.desktop.hover`（系统强调蓝）、按下取 `color.menu.desktop.pressed`，高亮行的文字、图标、勾选与张数统一提至纯白 `color.text.primary`；勾选标记 `common.check` 占 `menu.desktop.check.size`（13）列、字号 `menu.desktop.check.fontSize`（10）、与图标列间距 `menu.desktop.check.gap`（3），命令图标位于勾选列右侧、占 `menu.desktop.icon.size`（15）列、字号 `menu.desktop.icon.fontSize`（11）、与文本间距 `menu.desktop.icon.gap`（5）；分隔线 `color.menu.separator`（15% 白）、厚度 `menu.separator.thickness`（1）、上下留白 `menu.separator.paddingY`（5）、左右内缩 `menu.desktop.separator.inset`（16）；禁用项把标签、图标与张数同步降至 `color.menu.foreground.disabled`，不画状态层、不接收指针聚焦。整层配静态柔和阴影（`popup.shadow.offsetY` 8 / `popup.shadow.blur` 24 / `color.popup.shadow`）。右键菜单左上角对齐指针；下拉弹层以按钮宽为最小宽，不取 `menu.minWidth`。
- **Web 玻璃弹层（桌面 macOS 26/27 / 手机 iOS 26/27 双基准）**：菜单、筛选下拉、tooltip、星级来源浮窗与纯星级弹窗统一采用 `shell.bar.blur.radius` 的 CSS 背景高斯模糊，叠 `color.popup.background` × `popup.glass.web.surface.opacity`（0.68）、TOOLBAR-10 的单层方向性玻璃描边与静态柔和阴影（`popup.shadow.offsetY` 8 / `popup.shadow.blur` 24 / `color.popup.shadow`），不添加折射、玻璃高光动画、触摸弹跳或展开/收起阴影动效。外框圆角按控件基准分别取值：桌面菜单与下拉 `popup.glass.web.cornerRadius`（12）、手机形态菜单 `menu.mobile.cornerRadius`（26）、tooltip `tooltip.cornerRadius`（8）、桌面星级来源浮窗 `popup.ratingSources.cornerRadius`（20）、手机条目浮窗 `rating.popup.cornerRadius`（24）、纯星级弹窗全胶囊。桌面菜单项状态层左右内缩 `menu.web.item.inset`（5）、圆角 `menu.web.item.cornerRadius`（7），悬停/聚焦取 `color.menu.desktop.hover`（系统强调蓝）、按下取 `color.menu.desktop.pressed`，前景提至纯白 `color.text.primary`；分隔线取 `menu.separator.thickness`（1）/ `menu.separator.paddingY`（5）/ `menu.desktop.separator.inset`（16）。手机形态菜单宽 `menu.mobile.width`（248）、内边距 `menu.mobile.padding`（8）、行高 `menu.mobile.row.height`（40）、字号 `menu.mobile.row.fontSize`（15）、左右内边距 `menu.mobile.row.paddingX`（10）、行尾张数 `menu.mobile.count.fontSize`（14），状态层为整行胶囊圆角，分隔线上下留白 `menu.mobile.separator.paddingY`（6）；筛选菜单顶部呈现 3 列横向排序网格（高 `menu.mobile.sort.height` 56、圆角 `menu.mobile.sort.cornerRadius` 18、图标 16pt 与标签间距 `menu.mobile.sort.iconGap` 3、标签 `menu.mobile.sort.fontSize` 12、网格下留白 `menu.mobile.sort.marginBottom` 4），选中态 `color.menu.sort.selected`（20% 白）清晰高于未选中悬停，选中项悬停/按下逐级递进至 `color.menu.sort.selected.hover`（25% 白）/ `color.menu.sort.selected.pressed`（30% 白）。禁用项把标签、图标与张数同步降至 `color.menu.foreground.disabled`，不显示状态层、不接收指针聚焦。
- Android 的筛选、主图长按与「更多」菜单使用主窗口内玻璃面板，外观参照、取样配方、版本分级与点外/返回/读屏/焦点行为见 [platforms.md](../platforms.md#menu)（MENU-03@android）。

## MENU-04 弹出不改变观片布局 · 必须

- 长按弹出时主图不抬升、不缩小、不位移，菜单锚在触点；不得用整块主图作为弹出预览。
- 卡片打开星级弹窗（MENU-05）时不抬升卡片、不改变卡片几何与胶片栏滚动偏移，当前项也不变。
- 菜单收起后主图位置与弹出前一致；弹层期间主图继续渲染与响应尺寸变化，不冻结、不降级。
- 平台差异见 platforms.md（MENU-04@ios）。

## MENU-05 卡片入口：没有卡片菜单 · 必须

- 卡片没有独立的卡片级菜单项集合。触屏长按卡片打开星级弹窗（RATING-07），不弹主图菜单；移动端辅助点按（含右键）走同一入口。桌面辅助点按按 MENU-03 的原生菜单层级处理，允许继承主图菜单，具体见 platforms.md。
- 星级弹窗的条目格式按 RATING-04：完整文件名，放得下时附拍摄时间，冲突时按来源逐条列出。这也是触屏查看完整文件名的入口。
- 长按不得在抬起时被点选消费——不因弹出弹窗而切换主图；打开弹窗后同一次触摸按 RATING-07 继续交给弹窗星排；弹窗不改变卡片几何、胶片栏滚动偏移与当前项。
- 弹窗内点值整组写入（RATING-01/03），写回失败见 [state](state.md)。
- 平台差异见 platforms.md（MENU-05@ios、MENU-05@android、MENU-05@web）。

## MENU-06 文案、标点与图标 · 必须

- 文案固定：打开文件…、打开文件夹…、分享、转换 JPG、胶片栏、相似聚类、分析栏、控制栏、EXIF、雾天增强、工具…、设置…；沿用分区名，不使用"缩略图栏"等别名。macOS 系统菜单栏沿用同一文案，应用菜单另有「退出 PhotoViewer」，工具菜单另有「EXIF 详情…」与当前版本的「DINO 诊断… / CV 诊断…」，操作菜单使用设置中的命令名称。
- 打开窗口或选择器的项带省略号（…），纯开关项不带；省略号前不留空格，也不使用"..."。
- 主图菜单不显示快捷键列；macOS 系统菜单栏应用菜单的平台标准项按系统标准显示快捷键。主图菜单与 macOS 系统菜单栏的命令项必须显示前置图标，勾选项也保留图标；具体语义与资源映射按 `Design/icons.json` 的 `menu.*`、`command.*` 条目，不在本文另列，操作菜单沿用 TOOLBAR-04 的命令图标。
- **应当**：菜单用平台原生菜单控件，键盘可完成选择与取消；勾选不只靠颜色或图标表达。

## MENU-07 不可用项、空态与并发 · 应当

- 没有当前照片时，打开与栏位项照常可用；移动端「分享」与四端「雾天增强」置灰不可用；工具…与当前版本的 DINO/CV 诊断…可打开空态，EXIF 详情…按共享 EXIF 可用性置灰；操作菜单只保留「打开文件」可用，其余照片操作立即置灰，不等待图像加载通知。菜单显示前必须同步业务可用性，首次及后续打开均不得出现先启用、后禁用的过渡；macOS 的 NSMenu 实现见 [platforms.md](../platforms.md#menu)（MENU-07@mac）。
- 空筛选结果、全部照片不可解码时菜单仍可弹出，项集合不变，不根据列表内容推断可用性。
- 选择器被取消、写回失败、外部打开失败不改变菜单本身的状态；提示归 [state](state.md)。
- 打开菜单后系统弹窗、模态页、窗口失活或应用进入后台时关闭菜单，不残留浮层，也不在恢复前台时自动重弹。

## MENU-08 更多按钮 · 必须

- 手机形态的「更多」按钮（SHELL-08、SHELL-09）与 iPad 宽形态筛选控件的「更多」段（FILTER-07）打开同一份菜单，内容与顺序等于主图长按菜单（MENU-01），取同一份共享目录，不在第二处维护项集合；两者对同一状态给出同一勾选，手机形态同样在栏位组末尾含「EXIF」勾选项（宽形态菜单不含此项）。
- 每次打开按当前共享状态重建勾选（MENU-02），不缓存上一次结果；EXIF 项的勾选取手机形态 EXIF 开关，默认开，EXIF 显示项为空时勾选仍按开关显示，只是不出现 EXIF 块（SHELL-12）。
- 位置、收回、键盘语义与禁用规则同 MENU-03；展开期间暂停照片快捷键（INPUT-01）。
- 栏位显隐、雾天增强、工具与设置都经同一命令入口执行，按钮不复制业务逻辑。

## MENU-09 移动端分享项与二级菜单 · 必须

- **位置与范围**：仅移动端（iOS / iPadOS 与 Android）在主图长按菜单与「更多」菜单的打开组、`打开文件夹…` 正下方提供「分享」；桌面端不设此项。无当前照片时保留该项并置灰禁用（MENU-07）。
- **选项构成与顺序**：
  - 原文件组取当前照片组的全部文件，主文件（`PhotoGroup.Representative`）居首，伴侣文件按设置中的格式优先级紧随；每项主标题为大写扩展名（如 `HIF`、`ARW`、`JPG`），已知文件大小时以次级副标题呈现（如 `8.4 MB`、`42.3 MB`），不附加解释性文字。成片格式使用照片图标，RAW 使用文档图标。
  - 当照片组内不含通用成片格式（`.jpg` / `.jpeg` / `.png` / `.webp` / `.bmp` / `.gif`），即全部为不便传播格式（HEIF 族、RAW 族、TIFF 等）时，在发丝分隔线下方独立分组追加「转换 JPG」，转换源取主文件。
- **单选项与二级菜单**：
  - 分享选项仅有 1 项（如单张 JPG）时，一级「分享」为普通命令（右侧无箭头），点击直接关闭菜单并唤起系统分享。
  - 分享选项达到 2 项及以上（如 `HIF + ARW`、`JPG + ARW`、单张 `HIF` / `ARW`）时，一级「分享」为原生二级菜单入口（右侧显示 `›`）。
  - 展开二级菜单时，**一级菜单保持不关闭并留在后层轻微压暗，二级菜单直接叠加在「分享」原入口处**；二级菜单顶行即原入口（分享图标 +「分享」+ 向下收起箭头 `⌄`），点击顶行或后层菜单区域（及 Android 返回键）收起二级菜单回到一级；点击任一子项关闭整个菜单并执行分享；点击全部菜单外部关闭整个菜单。
- **转换 JPG 与系统分享**：
  - 「转换 JPG」解码主文件全分辨率、经色彩管理转换至 sRGB8 并按 EXIF 方向归正，以高质量编码至应用临时缓存目录后交系统分享；转换在后台执行，不阻塞观片交互，失败时经 4 s 非模态提示条（STATE-03）反馈。
  - 原文件分享直接将原文件（或可读取的临时副本）交系统分享表；不得修改或删除原文件。
