# 胶片栏（FILM）

**意图**：用一条可滚动的照片列表快速定位照片、看清每张的状态并直接评分；列表位置属于用户，只有用户明确"去某张"或改变排序、筛选、文件投影时才由程序滚动。

数值令牌：`film.*`、`motion.film.*`（见 [tokens.json](../tokens.json)）。平台实现与差异见 [platforms.md](../platforms.md#film)，验收状态见 [status.md](../status.md#film)。

## FILM-01 选中与定位分离 · 必须

改变当前照片负责主图与高亮；只有**显式定位请求**负责滚动。不得订阅所有当前照片变化无条件居中，也不得在列表重载时无条件居中。

| 操作 | 切换当前照片 | 主动定位 | 说明 |
|---|---|---|---|
| 点选卡片（鼠标/触摸） | 是 | 否 | 保持用户正在浏览的列表位置 |
| 上一张 / 下一张（按钮、快捷键、绑定的离散滚轮、适应态轻扫） | 是 | 是 | 每个入口都走同一导航命令并发出定位请求；到端点不环绕、不发新请求 |
| 切换上一张（Exchange） | 是 | 否 | 只恢复上一张，不等同于"上一张"；同时更新胶片栏锚点 |
| 打开新目标（文件、文件夹、外部打开、拖入、命令行） | 是 | 是 | 按 OPEN-08 完整刷新；当前目标见下一行 |
| 重复拖入或外部激活当前目录/当前照片 | 否 | 否 | 全量刷新（OPEN-08）；保留视口，当前照片已不存在时按 OPEN-04 取首项 |
| 排序键、方向或星级筛选条件变化 | 否 | 是 | 每次生效的用户变更在当次列表快照提交后定位一次；重复选择不发请求 |
| 文件格式启用/优先级或同名合并设置生效 | 否 | 是 | 一次设置提交合并为一次定位请求 |
| 评分引起的列表刷新 | 否 | 否 | 暂留规则见 FILM-06 |
| 手动滚动列表 | 否 | 否 | — |
| 普通窗口尺寸变化 | 否 | 否 | 只把偏移约束到合法范围 |
| 缩略图、EXIF、缓存状态就绪 | 否 | 否 | 只刷新卡片内容 |

上一张/下一张的参照：主图照片在当前列表中时以它为准（含相似面板点选后的主图），否则按 FILTER-05 以锚点在重算前列表中的位置为准。

## FILM-02 定位几何与动效 · 必须

- 沿列表主轴把当前卡片中心移到视口中心；横向列表只改 X，纵向只改 Y。不得只做"确保可见"。
- 内容长度 = 前导内边距 + 卡片数 × 卡片长度 + 相邻卡片间距之和 + 尾随内边距（`film.list.pad*`）。内容短于视口时：横向列表整段在视口内居中（`film.list.padLeft` 为首项起点下限），纵向列表自顶边起排。
- 目标偏移 = `卡片起点 + (卡片长度 − 视口长度) / 2`，夹到 `[0, max(0, 内容长度 − 视口长度)]`。首尾允许不居中；短列表不制造空白强行居中。
- 动画时长 `motion.film.scroll.duration`，缓动 `motion.film.scroll.easing`（三次缓出 `1 − (1 − t)³`）；距离小于 1 逻辑点不播放。
- 主图立即切换，不被动画阻塞。
- 新请求取消旧动画，从**当前显示位置**接续，最后一次请求生效；不回跳到旧起点。
- 当前项不在筛选结果中、列表为空、栏位隐藏或视图关闭时不启动定位。布局就绪后按真实卡片几何计算；虚拟化不能成为不定位的理由。
- 动画经过的可见卡片照常加载缩略图。

## FILM-03 用户接管与减少动态效果 · 必须

- 用户点选卡片、滚动列表、拖动滚动条或触摸列表时，撤销尚未执行的定位请求和正在播放的动画，位置交还用户。
- 列表替换、方向变化、栏位隐藏、视图关闭时废弃旧目标；下一次显式请求按最新几何重新计算。
- 系统开启减少动态效果时直接定位到终点，触发条件不变。

## FILM-04 方向、顺序与滚轮 · 必须

- 行布局为横向单行，列布局为纵向单列；屏幕顺序严格等于筛选后的业务顺序。
- 方向随布局切换；自动布局按窗口内容区方向，不按照片横竖。手机形态的轴向只由形态决定（竖屏横向、横屏纵向，SHELL-07），不沿用行/列设置。
- 普通鼠标纵向滚轮在横向胶片栏上滚动列表，不触发主图翻页；触控板惯性保留。
- **应当**：重新显示胶片栏、切换列表方向时显式定位当前项（视同一次 FILM-02 请求）；普通尺寸变化、评分或后台列表刷新不属于此列。

## FILM-05 卡片两档、几何与视觉规范 · 必须

卡片分大、小两档，共用同一套结构原则与视觉语言，均采用**单层底板、无描边**设计。

### 结构与尺寸推导

- **核心缩略图区域**：卡片核心为固定边长的正方形缩略图区（大档 `film.thumb.size` 80、小档 `film.card.small.thumb.size` 54），照片按原比例适应留边、不裁切、不拉伸，区域形状不随控件原生化变形。
- **卡片外框与推导公式**：卡片底板比核心缩略图区大一圈，上、左、右三侧等宽（大档 `film.card.thumb.inset` 5、小档 `film.card.small.thumb.inset` 2），底部扩展为固定高度的信息区（大档 `film.card.infoHeight` 50、小档 `film.card.small.infoHeight` 15）。卡片整体尺寸严格按公式提前计算，不因文本、角标或控件内容撑大：
  - 宽 = `缩略图边长 + 2 × 上左右边距`（大档 `film.card.width` 90，小档 `film.card.small.width` 58）
  - 高 = `上边距 + 缩略图边长 + 底部信息区高`（大档 `film.card.height` 135，小档 `film.card.small.height` 71）
- **卡片间距与容器分层**：卡片自身外边距与相邻卡片间距按**卡片档位**定义（大档 `film.card.spacing` 6、小档 `film.card.small.spacing` 4）；滚动容器内边距按**屏幕形态**定义（宽形态四侧各 `film.list.pad*` 10；手机形态交叉轴两侧及主轴停靠端均取 `shell.phone.rowInset` 8，见 FILM-07）。滚动容器交叉轴厚度严格等于 `卡片对应轴尺寸 + 容器交叉轴两侧内边距`（宽形态横向带高 `film.band.height` 155、列宽 `shell.filebar.content.width` 110）。
- **选档规则**：宽形态固定使用大档，不因窗口缩小或打开相似面板而降为小档（相似面板也只有大档）。手机形态按胶片栏主轴可用长度选档：扣掉手机形态主轴两端内边距（2 × `shell.phone.rowInset`）后放得下至少 5 张大档卡片步长就用大档，否则用小档；可见张数按胶片栏整条主轴长度 ÷ 卡片步长计（胶片栏贯穿屏幕，卡片可滚到按钮下方），两档都必须保证不少于 5 张。

### 同心圆角链

两档各自独立满足同心圆角约束（$R_{\text{外}} = R_{\text{内}} + \text{等距内缩}$），卡片底板、缩略图区与叠压角标三级同心：

- **大档**：右上角抖动标记圆角 `film.card.badge.cornerRadius`+ 相对缩略图内缩 `film.card.badge.inset`= 缩略图圆角 `film.thumb.cornerRadius`；缩略图圆角 + 上左右边距 `film.card.thumb.inset`= 卡片圆角 `film.card.cornerRadius`。
- **小档**：右下角星级胶囊高 `film.card.small.badge.height`（12，半径 6）+ 相对缩略图内缩 `film.card.small.badge.inset`= 缩略图圆角 `film.card.small.thumb.cornerRadius`；右上角抖动正圆直径 `film.card.small.shakeDot.size`（12，半径 6）+ 内缩 `film.card.small.shakeDot.inset`= 8，与缩略图右上圆角同心且与右下星级胶囊同高对称；缩略图圆角 + 上左右边距 `film.card.small.thumb.inset`= 卡片圆角 `film.card.small.cornerRadius`。

### 内容构成与节点坐标

| 档 | 内容 |
|---|---|
| 大档 | 缩略图、右上角圆角矩形抖动图标徽标、文件名、拍摄时间（或相似度条）、完整六格星级 |
| 小档 | 缩略图、右下角星级胶囊、右上角抖动图标、文件名 |

大档内部节点坐标相对卡片底板（90×135）：

| 节点 | 位置与尺寸 |
|---|---|
| 缩略图区 | 左上 `film.card.thumb.inset`，边长 `film.thumb.size` |
| 抖动标记 | 缩略图区右上角内缩 `film.card.badge.inset`，尺寸 `film.card.badge.size`见方，圆角 `film.card.badge.cornerRadius` |
| 文件名 | 水平居中、宽 `film.card.name.width`（80，与缩略图同宽），y = `film.card.name.y`，行高 `film.card.name.height` |
| 第二行 | 水平居中、宽 `film.card.secondLine.width`，y = `film.card.secondLine.y`，行高 `film.card.secondLine.height` |
| 星级行 | y = `film.card.star.y`，六个 `film.card.star.size`见方按钮无间距、在卡片内水平居中；底部留白 5 |

小档内部节点坐标相对卡片底板（58×71）：

| 节点 | 位置与尺寸 |
|---|---|
| 缩略图区 | 左上 `film.card.small.thumb.inset`，边长 `film.card.small.thumb.size` |
| 星级胶囊 | 缩略图区右下角内缩 `film.card.small.badge.inset`，高 `film.card.small.badge.height`、圆角为高的一半（6），宽度随内容收缩 |
| 抖动图标 | 缩略图区右上角内缩 `film.card.small.shakeDot.inset`，直径 `film.card.small.shakeDot.size` 正圆（圆角 6），与缩略图右上圆角同心 |
| 文件名 | 水平居中、宽 `film.card.small.name.width`（54，与缩略图同宽），y = `film.card.small.name.y`，行高 `film.card.small.name.height` |

### 视觉状态与行为

| 元素 | 规则 |
|---|---|
| 底板与选中态 | 大小两档均无描边：未选中为全透明 `color.film.card.background` + 浅色文字 `color.film.card.name`；当前项为 50% 白 `color.film.card.selected.background` + 黑色文字 `color.film.card.selected.name`。身份取"当前照片"（胶片栏取锚点，相似面板取主图显示项），不取"鼠标所在"；卡片与星级均不提供悬停外观 |
| 缩略图槽 | 大小两档未选中底色均为 `color.film.thumbnail.well`，选中底色均为 `color.film.thumbnail.selected.well`（50% 黑 #80000000），以标定方形区域并保证观片色感 |
| 文件名与格式标签 | 卡片（含大档、小档与相似聚类面板）将文件名主体（去掉最后一个扩展名）与格式标签拆分展示，整体在文件名槽内水平居中；大档文件名 `film.card.name.fontSize` 半粗、小档 `film.card.small.name.fontSize` 半粗。格式集合取卡片对应文件或同名合并组内各已启用格式的规范标题（按当前格式优先级排列并去重，全大写：`JPG`、`HEIF`、`PNG`、`TIFF`、`WEBP`、`RAW`、`BMP`、`GIF`；首字母依次为 `J`、`H`、`P`、`T`、`W`、`R`、`B`、`G`）。按槽宽从宽到窄依次尝试以下档位，取首个整体不超宽的形态，绝不为容纳标签而截断文件名主体，也不将多格式合并组退化为单格式标签：<br>1. **完整并排**：主体 + 各格式完整标题标签并排（如 `JPG`，或 `JPG` `RAW`）；<br>2. **紧凑格式**：同一档内只按格式组合选择唯一形态。组内恰好为 `{JPG, RAW}` 或 `{HEIF, RAW}` 两种常用格式时，主体 + 单枚 `+` 连接的首字母组合标签，顺序随格式优先级（`J+R` / `R+J` / `H+R` / `R+H`）；其他组合（含单格式）使用主体 + 各格式首字母标签并排（如 `J`，或 `J` `P`）；<br>3. **仅完整文件名主体**：隐藏全部标签，完整显示主体；<br>4. **尾部省略**：隐藏全部标签，仅当主体自身超宽时尾部省略截断。无扩展名或未匹配已支持格式时直接走第 3–4 档。<br>行内标签垂直居中于文件名行，高 `film.card.formatTag.height`（小档 `film.card.small.formatTag.height`）、字号 `film.card.formatTag.fontSize`（小档 `film.card.small.formatTag.fontSize`）粗体、左右内边距 `film.card.formatTag.paddingX`（小档 `film.card.small.formatTag.paddingX`）、最小宽 `film.card.formatTag.minWidth`（小档 `film.card.small.formatTag.minWidth`）、圆角 `film.card.formatTag.cornerRadius`（小档 `film.card.small.formatTag.cornerRadius`）；主体与首枚标签间距 `film.card.formatTag.nameGap`（小档 `film.card.small.formatTag.nameGap`），并排标签间距 `film.card.formatTag.gap`（小档 `film.card.small.formatTag.gap`）。标签底色随文字色半透弱化（未选中 `color.film.card.formatTag.background`、选中 `color.film.card.selected.formatTag.background`），标签文字做真 Alpha 镂空（DestinationOut），透出下层卡片底板与背景材质。完整合并显示名（格式见 FILTER-02）保留在桌面悬停提示、触屏星级弹窗条目（RATING-04）与无障碍读屏名称中 |
| 第二行（仅大档） | 拍摄时间 `MM-dd HH:mm`（照片当地时间）：取共享照片日期，EXIF 缺失时回退文件时间；`film.card.secondLine.fontSize` 粗体、颜色随选中态取 `color.film.card.secondLine.text` / `color.film.card.selected.secondLine.text`（文件名色 60% 不透明）；完整时间 `yyyy-MM-dd HH:mm:ss zzz` 可查看；相似面板中改为相似度（见 SIM-04）；小档不显示 |
| 评分（大档） | 0–5 星，字号 `film.card.star.fontSize`，点亮为金色实心 `rating.starFilled`、未点亮为灰色描边 `rating.star`（`color.star.*`），有独立清零叉（`rating.clear`，字形 `film.card.clearGlyph.size`，`color.star.clear`）；选中卡片的空心星与清零叉改用黑色 `color.film.card.selected.name`，点亮黄星与冲突三角保持原色并施加字形投影（`color.film.card.selected.starShadow`、`film.card.star.shadow.blur`、`film.card.star.shadow.offsetY`）。星级显示取代表文件内嵌 Rating，点星改该卡片所属组的全部实际来源（RATING-01/03）。组级星级冲突时 0 号位置改为红色警示三角（`rating.warning`、`color.star.conflict`），点三角只打开星级弹窗（RATING-04）、不写值。已拒绝（-1）不点亮任何星 |
| 评分（小档） | 缩略图右下角胶囊底衬 `color.film.card.smallBadge.background`，字号 `film.card.small.badge.fontSize`，内容为金色实心星 + 白色粗体数字（`color.film.card.badge.foreground`）；0 星且无冲突时不显示，组级冲突时由红色警示三角直接替换金色实心星位置（正星显示警示三角 + 数字，0 星冲突时仅显示警示三角）。不设逐星点击目标，点按即选中卡片 |
| 抖动 | 仅 `IsShake == true` 时显示，未分析不显示，不推断为正常。大小两档均使用半透黑底衬（`color.film.card.smallBadge.background`）承载无投影橙黄（`color.film.shakeBadge`）的 `film.shake` 图标：大档在缩略图右上角显示边长 `film.card.badge.size`、圆角 `film.card.badge.cornerRadius`、内缩 `film.card.badge.inset` 的同心圆角矩形，图标字号 `film.card.badge.fontSize`（与大档星级同尺）；小档在缩略图右上角显示直径 `film.card.small.shakeDot.size`、内缩 `film.card.small.shakeDot.inset` 的同心正圆，图标字号取 `film.card.small.badge.fontSize`（横宽双圆符号在正圆内略收 1 点以避免贴边）。大小两档的抖动图标均为可点击入口（小档在右上角适度扩展透明触控命中区且不与星级角标重叠）：点击不切换主图、不选中父卡片，在图标旁朝主图内侧弹出轻量浮层（展开方向与卡片星级弹窗同表，整体夹在安全区内），显示 `film.shake` 图标与该照片的抖动判定标签（`强旋转抖动` / `旋转抖动` / `平移抖动`）；再次点击同一入口只关闭，点击外部、`Esc`、切图、列表滚动/重载、布局重排或隐藏胶片栏时关闭 |
| 加载与失败 | 卡片身份与几何不等解码；缩略图与日期异步补齐；未就绪显示加载指示，解码失败显示 `common.photoPlaceholder`（字号 `film.card.placeholderGlyph.fontSize`、`color.text.secondary`）；重验证期间保留已绘制缩略图，失败后才退回占位。解码失败的卡片仍可选为主图，不显示伪造图像 |
| 无筛选结果 | 列表区留空，不显示占位文字；保留筛选控件，不自动改用户条件 |

- **输入分流**：间接指针（鼠标、触控板）点大档的星写值——不切主图、不选中父卡片（FILM-06）；直接触摸不响应星，点星级行等同点卡片，只选中、不写值。
- 触屏长按卡片打开星级弹窗（RATING-07，含桌面触屏与移动端）；移动端辅助点按（含右键）卡片同样打开星级弹窗。桌面端仅直接触控长按卡片打开星级弹窗，鼠标长按与鼠标右键均不触发卡片星级弹窗（桌面右键仍按原生菜单层级处理）。弹窗条目的文件名与时间格式按 RATING-04，这也是触屏查看完整文件名的入口。
- 卡片没有上下文菜单（MENU-05）。

## FILM-06 评分与筛选的连续性 · 必须

- 评分写回成功（`Applied` 或 `NoChange`，见 [RATING-03](rating.md)）后更新内存与筛选。
- 当前照片因改星不再符合筛选时**暂留**在列表中，切走后再移除；暂留项计入计数，列表与计数一致。
- 评分操作不改变当前主图身份。
- 写回失败或补偿不完整时星级保持原值，按 [STATE-03](state.md) 给出提示；冲突指示与星级弹窗按磁盘真实来源状态保留（[RATING-01](rating.md)、[RATING-04](rating.md)）。
- 外部应用改了星级或增删 sidecar 后，按 OPEN-08 的刷新重新读取。写入与同名同步流程见 [architecture](../architecture.md) §5.3。

## FILM-07 移动端胶片栏贯穿与停靠 · 必须

- 手机形态的胶片栏沿主轴贯穿到窗口边缘（竖屏左右、横屏上下），主轴方向不设裁切框；横屏列表全高下穿系统滚动边缘，入口合体与上下张作为滚动边缘元素盖在列表上。
- 手机横屏（刘海侧列）：胶片条靠主图侧收进列尾，卡片外框、筛选/更多合体与可见的上下张共用同一条内容末端锚点（SHELL-09）。每档保留自身交叉轴内边距，靠刘海一侧的卡片内边距让进安全区；列表在刘海所在中段独立避让，不把刘海宽度从整条列表或顶部入口扣除。
- 首末张卡片靠内容留白停靠：竖屏两端各留一份 `shell.phone.rowInset`；横屏首卡停在入口合体末端后一份 `shell.phone.rowInset`，末卡停在上下张上缘前同一份间距（无上下张时距底边同样一份）。卡片本身不内缩。
- 横屏胶片栏从入口合体与可见的上下张合体下方滚过，边缘模糊按 SHELL-12 优先使用系统滚动边缘效果，无系统滚动边缘效果的平台在支持窗口内背景模糊的条件下按 `film.topEdgeBlur.*` 施加顶/底边缘渐糊（上下张隐藏时不施加底部渐糊）；胶片栏关闭时列表、边缘渐糊与刘海侧背景隐藏，入口合体保持原位裸浮，主图避让仍到同一列缘。
- 短列表不滚动，卡片按停靠线自起点排列。
- 宽形态左右布局的胶片栏同样纵贯窗口上下缘，筛选控件浮在列表上方；移动端左列靠主图侧对齐，卡片外框与筛选组共用内容末端锚点。首张通过内容留白停在按钮之外，滚动时可从按钮下方经过，顶部按上述规则施加边缘模糊，不按按钮下缘裁切列表；关闭文件栏时筛选控件与列表一起隐藏。
- 纵向胶片栏（宽形态左右布局与手机横屏）的竖向滚动指示器顶端退让至首卡停靠线以下；手机横屏上下张合体可见时，滚动指示器底端同步退让至上下张上缘（末卡停靠线）以上。
- 手机竖屏胶片栏的卡片外框到上下相邻内容/背景内缘只取一份 `shell.phone.rowInset`，不将栏位与列表的交叉轴内边距相加；左右沿窗口贯通，不额外套入底部按钮的贴角边距。横向胶片栏的滚动指示器使用系统滚动视图默认位置，不另做顶部定位。
