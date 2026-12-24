# PhotoViewer.Web — Web 参考壳

浏览器参考壳（平台代号 `web`）：只依据 `Design/` 实现宽/手机主屏，照片为程序化合成；宽形态主屏控件的形状、材质层次与状态出现方式参照 macOS 原生壳外观，不链接 .NET 代码。主屏按钮与弹层使用统一的 CSS 高斯模糊、半透明色层和方向性描边，不使用浏览器原生菜单，不模拟折射、玻璃融合或触摸动效。

上游规范：[Design/README.md](../Design/README.md) · [Design/platforms.md](../Design/platforms.md)
规范索引与缺口台账：[Design/spec/00-principles.md](../Design/spec/00-principles.md) · [DEV.md#web-参考壳](../DEV.md#web-参考壳) · [Plans/web-shell-gaps.md](../Plans/web-shell-gaps.md)。

## 结构与分层

```text
index.html                     # 唯一页面：加载 src/main.js
package.json                   # type: module；test / serve 脚本，零依赖
src/
  main.js                      # 启动入口：读查询参数、建 app、挂载各分区组件
  locale.js                    # 语言引导：查询参数 / 设置 / 浏览器语言 → 共享文案运行时
  tokens.g.js                  # 生成产物（禁手改）：基准令牌与 platformTokens 平台覆盖
  icons.g.js                   # 生成产物（禁手改）：语义 ID → Fluent 码位与 Regular / Filled 状态
  assets/                      # Fluent WOFF2 子集与上游许可证
  core/                        # 纯逻辑：无 DOM、无全局状态，可在 Node 单测
    types.js  edition.js  tokens.js  clock.js  settings.js  library.js  filter.js  rating.js
    viewport.js  filmscroll.js  features.js  input.js  session.js  analysis.js  similarity.js  exifformat.js
    app.js                     # 主屏模型：整合以上模块，对外只暴露状态快照、动作与事件
    layout/                    # 分区与各区几何（只依据 spec + tokens 推导）
      index.js                 # computeLayout：分区汇总，注入 measureText
      text.js                  # 文本宽度近似：CJK/全角 1 em，其余 0.55 em
      form.js  partition.js  filterbar.js  film.js  card.js  controlbar.js  analysis.js  similarity.js  ratingpopover.js
  render/                      # 浏览器实现：procedural / decoder / store / thumbs
  shell/                       # DOM 组件：订阅 app 事件按区域增量更新，不整窗重建
    dom.js  icons.js  menu.js  tooltip.js  app.css  # app.css 含共享玻璃材质与状态原语
    filterbar  filmstrip  card  similarity  photo  analysis  controlbar  exifbar  picker  ratingsources
  checks/index.js              # ?check=<模块|all> 页内行为检查，按设计 ID 出报告
  demo/panel.js  panel.css     # ?demo 演示面板：尺寸、安全区、设置、故障注入、几何导出
tests/                         # node --test，测试名以设计 ID 开头
dev/                           # 开发用 harness 与 render-preview（不进产品）
tools/export-geometry.mjs      # 导出几何 JSON（--profile / --edition / --form）
tools/subset-icons.py          # 由 Design/icons.json 与共享归一 Fluent TTF 生成语义目录和 WOFF2 子集
```

- **依赖方向**：`main.js → core/ + render/ + shell/ + demo/`；`shell/ → core/app.js → core/*`，`shell/` 可只读调用 `render/` 的几何与朝向工具。
- **分层边界**：`core/` 不得引用 `shell/`、`render/`、`document`、`window`；时间一律经 `clock.js`，便于假时钟断言。

## 本模块硬约束

- 只依据 `Design/`（`spec/`、`tokens.json`、`icons.json`、`platforms.md`）实现，不从其他平台源码抄常量；规范缺口登记到 `../Plans/web-shell-gaps.md`。
- `src/tokens.g.js` 由仓库根执行 `python3 Tools/generate-design-tokens.py` 生成，禁手改；
  `src/icons.g.js` 与 `src/assets/` Fluent 子集由 `python3 PhotoViewer.Web/tools/subset-icons.py` 生成（需要 fonttools + brotli，`pyftsubset` 可用 `PYFTSUBSET` 指定）。
- 状态唯一归 `src/core/app.js`，`src/shell/` 只做 DOM 渲染与事件转发，不缓存第二份状态。
- 代码注释只在实现设计规则的关键分支写 `// FILM-03: <为什么>`，不写阶段号；纯 ES module、零第三方运行时依赖。
- 平台差异统一登记在 `../Design/platforms.md`（`@web`），本目录不另存差异清单。
- 单位：几何一律为逻辑点（CSS px = pt），物理 100% 用 `devicePixelRatio` 换算。
- 图标统一用 `icons.g.js` 中的语义 ID 与共享 Fluent 字形，不写内联 SVG；字形放在 `aria-hidden="true"` 的 span 里，纯字形控件由 `aria-label` 提供可访问名。
- 风格：4 空格缩进、双引号、分号、命名导出。

## 运行与检查

开发命令、VS Code Tasks、令牌生成与无头 Chrome 检查见 [DEV.md#web-参考壳](../DEV.md#web-参考壳)；ES module 必须经本地静态服务打开，`file://` 会被浏览器拦截。
常用参数：`?check=all` 跑页内检查，`?demo` 打开演示面板，`?edition=standard|ai` 选构建变体，`?platform=mac` 切 mac 配置档，`?lang=system|zh-CN|en-US` 覆盖界面语言。
页内规则细节按需查 [Design/spec/](../Design/spec/00-principles.md)，不在本文件复述。
