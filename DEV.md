# PhotoViewer 开发与发布指南

日常构建、运行和发布统一使用 VS Code Tasks。本文只保留环境要求与操作方式；架构和实现约束见各模块 `AGENTS.md`，任务过程与验收结果放在 `Plans/`，设计状态放在 `Design/status.md`。

## 环境准备

- 安装满足仓库 `global.json` 的 **.NET SDK**，以及 VS Code 的 **C# Dev Kit**、**C#** 扩展。
- **Windows**：发布需安装 Visual Studio / Build Tools 的 Release x64 C++ Redistributable 组件，供脚本取得官方 CRT；不从 Windows 系统目录复制 DLL。
- **macOS / iOS**：安装 Xcode，执行 `sudo dotnet workload install macos ios`。Xcode 与 workload 版本须匹配；临时关闭版本校验的配置在升级工具链时应复核。
- **Android**：安装 `dotnet workload install android`、JDK 17+ 和 Android SDK。macOS 默认 SDK/ADB 路径为 `~/Library/Android/sdk`；Apple Silicon 模拟器使用 `arm64-v8a` 镜像。
- **本地专属内容（不入库）**：iOS 的 `Tools/RefreshIosProfile/Local.xcconfig`（Team ID）与 `PhotoViewer.iOS/ExportOptions.AppStore.Local.plist`、Android 的 `signing.json` 与 `keystore/`，分别由同目录 `.sample` 或 `setup-android-signing.sh` 生成；`TestCase/` 是本地自备照片样本（`Tools/ColorEngineLutCheck` 等可选工具用），`native-p2-raw/` 是 RAW 就地评分冒烟用的副本；DINOv3 模型受许可约束不入库，见 [DINOv3 ONNX 模型](#dinov3-onnx-模型)。除这些与本机凭据外，构建、运行与验收所需文件都随仓库分发。
- 若不同平台需要不同 SDK，使用临时目录中的 `global.json` 与绝对项目路径构建，不为本机环境随意改仓库 SDK 约束。

通过 `F1` → **Tasks: Run Task** 选择任务，不使用通用 UI Publish 菜单代替项目发布脚本。**Clean Build Caches (All Platforms)** 会清理平台 `bin/obj` 及相关工具链缓存，仅在版本切换或疑似脏缓存时使用。

## 运行与调试

四个平台的 Debug / Release 均使用原生壳。

### Windows

| Task | 用途 |
|---|---|
| **Debug Windows (Standard / AI)** | 构建并启动对应版本的 WinUI 3 原生壳。 |
| **Run Windows (Standard / AI)** | 启动已有对应版本构建，不重新编译。 |
| **Check Windows Native (Standard / AI)** | 构建并运行对应版本的隔离冒烟，结束后自动关闭；失败退出码为 1。 |
| **Check Windows Color (Standard / AI)** | 构建并运行对应版本的隔离色彩专项（真实 JPEG/HEIF/RAW、显示器 ICC、GPU 输出切换），报告 `color-checks.json`；不改系统显示配置，真屏/跨屏结论另验。 |

两个产品各自使用 `PhotoViewer.Windows/bin/<standard|ai>/` 与 `obj/<standard|ai>/`，共享工程 `PhotoViewer/` 同样按版本隔离。命令行构建、restore、运行与发布都必须显式传 `-p:PhotoViewerEdition=standard|ai`，缺失或非法值直接报错；直接构建或还原 `PhotoViewer.sln` 同样须显式传入该参数。Tasks 已带参数。两版只支持 `win-x64`，应用 ID 分别为 `cc.xiaojh.PhotoViewer` / `cc.xiaojh.PhotoViewer.AI`，单实例键、激活目标和私有状态各自独立；设置、视图状态、三库、日志与缓存各自落在 `%LOCALAPPDATA%\PhotoViewer` / `%LOCALAPPDATA%\PhotoViewer AI`。显示名分别为 `PhotoViewer` / `PhotoViewer AI`（空格；分发包文件名仍用 `PhotoViewer-AI`）。

从仓库根直接打开图片或文件夹：

```bash
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard -- "D:/photos/a.jpg"
```

专项参数追加在 `--` 后：`--pv-native-settings`、`--pv-native-tools`；各自的 `-hold` 变体保持窗口供目视。`--pv-native-activation-check` 验证单实例二次激活（本进程持键并拉起第二个进程，核对转发、定位与退出码；数据仍走隔离目录）。报告位于工作目录的 `artifacts/acceptance/native-win-acceptance/`。检查范围与工程约束见 [Windows 模块手册](PhotoViewer.Windows/AGENTS.md)。

需要固定素材的验收用 `--pv-acceptance-fixtures=<Fixtures 目录绝对路径>` 显式给出，以下示例在仓库根执行（`$PWD` 只在仓库根取到该目录；从别处启动就换成素材目录的绝对路径，不要把某台机器的盘符路径写进配置）：

```bash
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard -- --pv-native-smoke "--pv-acceptance-fixtures=$PWD/Fixtures"
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard -- --pv-native-color "--pv-acceptance-fixtures=$PWD/Fixtures"
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=ai -- --pv-native-smoke "--pv-acceptance-fixtures=$PWD/Fixtures"
```

素材根目录是唯一输入来源：不按启动工作目录、程序目录或祖先目录搜索，也不读环境变量兜底。缺参、空值、重复、相对路径、目录不存在或该套验收所需文件缺件都在创建窗口前失败——退出码 1，隔离启动日志与 `fixture-checks.json` 记 `FAIL` 并列出缺失项。每套只要求自己用到的文件：AI 冒烟的 `jpeg-large/color-p3-large.jpg`、设置专项的色卡、色彩专项的 `jpeg/color-{srgb,p3,adobe,untagged-adobe}.jpg` + `heif/color-{srgb,p3}.heic` + 两张 `raw/*.ARW`、双版本往返的 12 张 JPEG。输入只读，与输出参数 `--pv-acceptance-output` 分离：报告、设置、数据库与检查自建的副本都写在输出目录，不落素材目录。不需要外部素材的入口（标准版冒烟、工具、发行版能力、自生成素材的检查、自选照片的压测）可以不传，显式传错仍然失败。**Check Windows Native / Check Windows Color** 四个 Task 已传 `${workspaceFolder}/Fixtures`，发布脚本传自身仓库根下的 `Fixtures/`，因此验收不依赖启动工作目录。

性能与压测入口同样使用隔离设置、数据库与日志（`artifacts/acceptance/native-win-acceptance/`），不触碰用户设置与照片：

```bash
dotnet build PhotoViewer.Windows -c Release -p:PhotoViewerEdition=standard -p:PhotoViewerAcceptance=true -p:PhotoViewerBenchmark=true
"./PhotoViewer.Windows/bin/standard/Release/net10.0-windows10.0.19041.0/win-x64/PhotoViewer.Windows.exe" "--pv-perf-probe=D:/photos/A7C2"
"./PhotoViewer.Windows/bin/standard/Release/net10.0-windows10.0.19041.0/win-x64/PhotoViewer.Windows.exe" "--pv-stress=D:/photos/A7C2" --pv-stress-count=100 --pv-stress-mode=browse --pv-stress-seed=42 --pv-stress-think-ms=800
```

Release 正式构建不编译端内验收、性能探针与压测驱动：Release 下运行端内验收/探针须显式传 `-p:PhotoViewerAcceptance=true`（定义 `PHOTOVIEWER_ACCEPTANCE`），运行压测须显式传 `-p:PhotoViewerBenchmark=true`（定义 `PHOTOVIEWER_BENCHMARK`）；发布脚本的正式发行包不传这两个参数，发行包因此不含验收、探针与压测代码。

探针按 HIF / ARW / JPG 各取 6 张（首张预热）分段计时，写 `perf-probe.txt` 后自行退出；ARW 另测一次 WIC 开发下的代理/Full 派生时间、像素字节账，并与正常解码产物逐字节对照（会额外占用测试内存，不代表普通浏览的进程峰值）。压测按展示列表连翻，逐张写 `logs/stress-flip.jsonl`。`--pv-stress-mode=sequential|ab|browse` 决定翻页序列：`sequential` 按列表逐张推进（缺省）、`ab` 在最近两张之间来回切、`browse` 按真实选片在向前推进与锚点 ±3 窗口回跳之间切换，并可用 `--pv-stress-seed=<int>` 固定随机序列（同种子同序列）、`--pv-stress-think-ms=<int>` 在每翻前模拟看图停顿（0–10000 ms，不计入上屏延迟）；Windows 的完成阶段是 `present-return`（目标代际正式纹理绑定且 Present 返回，不等同屏幕扫描完成），另记 `pixelsReadyMs` 与就绪后提交时间。`done.extra` 区分同步/异步上传、真实上传与缓存命中、暂存创建/映射/目标创建/拷贝/mip/后台墙钟、Render/Present、UI 心跳及内存账。可加 `--pv-stress-window=3000x1800` 固定物理窗口、`--pv-stress-full` 强制 Full、`--pv-stress-budget-mb=2048` 模拟小应用预算；模拟不代表小内存真机。`--pv-stress-count` 大于列表长度时循环翻页，`ab` 模式持续切前两张。所有隔离入口支持 `--pv-acceptance-output=artifacts/acceptance/<本轮目录>` 分开保存报告。`--pv-native-upload` 可独立跑异步代际/真实GPU像素/持续压力回归，同时也属于完整 smoke。

### Android

设备需通过 ADB 连接，也可先启动 arm64 模拟器。

| Task | 用途 |
|---|---|
| **Debug Android (Standard / AI)** | 构建、安装、启动对应版本，并打开 Logcat。 |
| **Install Android (Standard / AI)** | 仅安装已有对应版本构建。 |

两个产品各自使用 `PhotoViewer.Android/bin/<standard|ai>/` 与 `obj/<standard|ai>/`，共享工程 `PhotoViewer/` 同样按版本隔离；命令行构建、运行与发布都必须显式传 `-p:PhotoViewerEdition=standard|ai`，缺失或传入非法值时报错。ApplicationId 分别为 `cc.xiaojh.PhotoViewer` / `cc.xiaojh.PhotoViewer.AI`，两版可并存安装且沙盒各自独立、数据根各自落在沙盒 `files/PhotoViewer`；显示名分别为 `PhotoViewer` / `PhotoViewer AI`（空格；APK 文件名仍用 `PhotoViewer-AI`），只构建 `android-arm64`。

原生库产物在 `PhotoViewer.Android/NativeLibs/arm64-v8a/`：`PhotoViewer.Android/build-native-android-raw.sh` 生成 `libpvraw.so`（LibRaw 静态编入，附 `pvraw.txt` 与 LibRaw 许可证），`PhotoViewer.Android/build-native-android-hevc.sh` 生成 `libpvhevc.so`（仅 HEVC 解码的静态 FFmpeg，附 `pvhevc.txt` 与 FFmpeg 许可证），`PhotoViewer.Android/build-native-android-libheif.ps1` 生成 `libheif.so`（静态 `libde265` + 共享 `libheif`）；均已随仓入库。缺 `.so` 时对应路径自动回退（RAW 停用、HEIF 回落共享 libheif），不阻塞构建。

运行 `storage` / `rating-perf` 时，构建 Debug 包需额外传 `-p:PhotoViewerAndroidStorageChecks=true`，以注册验收专用 Provider。产物和中间文件分别位于 `bin/<edition>/checks/`、`obj/<edition>/checks/`；该参数仅支持 Debug。

原生验收夹具先推到 `/data/local/tmp`，再用 `run-as <实际ApplicationId>` 复制到对应应用的 `files/pv-fixtures`。启动组件的前半段是实际 ApplicationId，后半段 Java 类名固定为 `cc.xiaojh.PhotoViewer.AndroidBootstrapActivity`：

```bash
# 标准版
adb shell am start -n cc.xiaojh.PhotoViewer/cc.xiaojh.PhotoViewer.AndroidBootstrapActivity --es pv-open @files/pv-fixtures --es pv-check main
# AI 版
adb shell am start -n cc.xiaojh.PhotoViewer.AI/cc.xiaojh.PhotoViewer.AndroidBootstrapActivity --es pv-open @files/pv-fixtures --es pv-check main
```

`pv-check` 入口统一为 `--es pv-check <mode>`，报告写应用内部 `files/PhotoViewer/android-checks-<mode>-<standard|ai>.txt`（首行 `PASS n / FAIL m`）；每轮先 `am force-stop`，设备需解锁且屏幕可见。模式：

- 基线：`all`（连跑 `main`+`analysis`+`similarity`+`settings`+`tools`），以及单独运行的同名五项，其中 `similarity` 仅 AI 版。
- 独立（自带素材、不并入 `all`）：`edition`、`faults`、`form`、`layout`、`input`、`storage`、`filter`、`zoom`、`color`、`perf`、`background`、`gesture-perf`、`rating-perf`、`glass`。

素材放应用内部：通用夹具 `files/pv-fixtures`，另按模式放 `files/pv-check-zoom/`、`files/pv-check-raw/`（真实 ARW）、`files/pv-color-fixtures/`（`Fixtures/jpeg/color-*.jpg`、`Fixtures/heif/color-*.heic`、`Fixtures/jpeg-large/color-p3-large.jpg`）、`files/pv-rating-fixtures/`。`color` 需广色域真机，`--ez pv-srgb true` 或 `--ez pv-p3 false` 强制 sRGB 对照。架构与代码入口见 [Android 模块手册](PhotoViewer.Android/AGENTS.md)。

压测与探针（入口同在 `AndroidNativeShell`，报告与 pv-check 同目录，素材只读）：

| Extra | 作用 |
|---|---|
| `pv-stress=<文件夹>`（`@files/` 解析同 `pv-open`） | 翻页压测，逐张写 `acceptance/stress/logs/stress-flip.jsonl`，结束即退出 |
| `pv-stress-count=N` / `pv-stress-mode=sequential\|ab\|browse` | 翻页上限；`sequential` 逐张推进（缺省）、`ab` 最近两张对比切换、`browse` 前进与锚点 ±3 回跳交替 |
| `pv-stress-seed=N`（`--ei`） | `browse` 随机种子，同种子生成同一翻页序列（缺省 42） |
| `pv-stress-think-ms=N`（`--ei`） | 每翻之间模拟看图间隔（0–10000 ms，缺省 0，不计入上屏延迟） |
| `pv-perf-probe=<文件夹>` | 分段计时探针（HIF/ARW/JPG 各取 6 张、首张预热），写 `perf-probe.txt` 后退出 |
| `pv-perf-probe-target=N`（`--ei`） | 探针代理长边，缺省为屏幕物理长边 × 2 |

```bash
PKG=cc.xiaojh.PhotoViewer   # AI 版改为 cc.xiaojh.PhotoViewer.AI
adb shell am start -n "$PKG/cc.xiaojh.PhotoViewer.AndroidBootstrapActivity" --es pv-perf-probe @files/pv-perf
adb exec-out run-as "$PKG" cat files/PhotoViewer/perf-probe.txt
adb shell am start -n "$PKG/cc.xiaojh.PhotoViewer.AndroidBootstrapActivity" --es pv-stress @files/pv-stress-hif --ei pv-stress-count 60 --es pv-stress-mode browse --ei pv-stress-seed 42 --ei pv-stress-think-ms 800
adb exec-out run-as "$PKG" cat files/PhotoViewer/acceptance/stress/logs/stress-flip.jsonl
```

Release 包非 debuggable：模拟器 `adb root` 后从 `/data/data/<实际ApplicationId>/files/PhotoViewer/` 取报告，真机需用可调试 Release。端内验收与性能探针只在 Debug 或带 `-p:PhotoViewerAcceptance=true` 的构建中编译，压测驱动只在 Debug 或带 `-p:PhotoViewerBenchmark=true` 的构建中编译，Release 包运行对应入口须显式加对应参数。

### macOS

| Task | 用途 |
|---|---|
| **Debug Mac** | 构建、签名并启动标准版 `PhotoViewer.app`（不含 DINO/ONNX）。 |
| **Run Mac** | 启动已有标准版构建，不重新编译。 |
| **Debug Mac AI** | 构建、签名并启动 `PhotoViewer AI.app`，内置 DINO 模型与 ONNX Runtime。 |
| **Run Mac AI** | 启动已有 AI 版构建，不重新编译。 |

两个产品各自使用 `PhotoViewer.Mac/bin/<standard|ai>/` 与 `obj/<standard|ai>/`，共享工程 `PhotoViewer/` 同样按版本隔离 `bin/obj`，两版不复用还原资产与中间文件。命令行构建、运行与发布都必须显式传 `-p:PhotoViewerEdition=standard|ai`，缺失时构建直接报错，不走默认目录；上面的 Tasks 已带该参数。Bundle ID 分别为 `cc.xiaojh.PhotoViewer` / `cc.xiaojh.PhotoViewer.AI`，不使用 `.Mac` 后缀。两版三库、日志与缓存各自落在 `~/Library/Application Support/PhotoViewer` / `~/Library/Application Support/PhotoViewer AI`，设置与视图状态走各自 Bundle ID 的偏好域。构建只改写 `obj/<edition>/…/Info.plist` 副本，仓库内的 `PhotoViewer.Mac/Info.plist` 保持原样。

原生验收统一用 `--pv-native-smoke` 加一个套件参数，多数套件需要当前照片，启动时一并给照片或目录路径；从仓库根直接启动包内可执行文件，报告固定落 `artifacts/acceptance/native-p2-acceptance/`：

```bash
BIN="PhotoViewer.Mac/bin/standard/Release/net10.0-macos/osx-arm64/PhotoViewer.app/Contents/MacOS/PhotoViewer.Mac"
"$BIN" <照片或目录> --pv-native-smoke --pv-native-layout
```

| 参数 | 用途 |
|---|---|
| `--pv-native-layout` / `--pv-native-toolbar` / `--pv-native-filmstrip` | 主屏分区与标题栏、控制栏、胶片栏与筛选菜单 |
| `--pv-native-analysis` / `--pv-native-similarity` / `--pv-native-tools` / `--pv-native-settings` | 分析栏、相似面板、工具窗口、设置窗口 |
| `--pv-native-input` / `--pv-native-faults` | 主图输入（不加载照片）、失败注入 |
| `--pv-native-texture-cache` / `--pv-native-batch <JPEG>` / `--pv-native-edition-prepare\|-ai\|-standard` | 纹理缓存（无需素材）、AI 版批量吞吐、双版本往返 |

压测与探针（验收/探针/压测使用 `artifacts/acceptance/native-mac-acceptance/` 覆盖数据根：`perf-probe.txt` 与 `logs/stress-flip.jsonl` 都在该根下；smoke 报告仍在 `artifacts/acceptance/native-p2-acceptance/`）：

```bash
"$BIN" --pv-stress=<文件夹> --pv-stress-count=60 --pv-stress-mode=browse \
  --pv-stress-seed=42 --pv-stress-think-ms=800                       # logs/stress-flip.jsonl，需手动退出
"$BIN" --pv-perf-probe <目录>                                          # perf-probe.txt，完成即退出
```

端内验收与性能探针只在 Debug 或带 `-p:PhotoViewerAcceptance=true` 的构建中编译，压测驱动只在 Debug 或带 `-p:PhotoViewerBenchmark=true` 的构建中编译；`$BIN` 指向 Release 包时按对应参数重建后再跑验收、探针或压测。

连跑多套前先删 `artifacts/acceptance/native-p2-acceptance/settings.json`（设置套件会改动倍率预设，影响 layout）。架构与代码入口见 [macOS 模块手册](PhotoViewer.Mac/AGENTS.md)。

### Web 参考壳

| Task | 用途 |
|---|---|
| **Serve Web** | 在 `PhotoViewer.Web/` 起本地静态服务，浏览器打开 `http://localhost:8080/`（ES module 不能经 `file://` 加载）。 |
| **Test Web** | 校验令牌与共享/Web 图标产物最新，并运行 `node --test` 纯逻辑单测。 |

运行页面与 Node 单测只需 Node 18+；令牌与图标生成/校验还需 Python 3、fontTools 和 brotli。推到 `main` 后由 `.github/workflows/web-pages.yml` 先跑产物校验与单测，再发布到 GitHub Pages（需在仓库设置中把 Pages 来源设为 GitHub Actions）。

页面参数追加在 `http://localhost:8080/` 后：`?check=all|<模块>` 跑页内行为与静态几何检查并按设计 ID 出报告，`?check=mac` 只跑 mac 配置档；`?demo` 打开窗口外演示面板；`?edition=standard|ai` 选择构建变体（缺省 `ai`，只用于 EDITION 差分验收）；`?platform=mac` 切到 mac 配置档；`?empty` 空态启动，`?folder=<id>` 指定首个文件夹。

令牌产物 `PhotoViewer.Web/src/tokens.g.js` 由仓库根生成，不得手改：

```bash
python3 Tools/generate-design-tokens.py           # 生成 C# / Web 令牌
python3 Tools/generate-design-tokens.py --check   # 只校验是否最新
```

无头跑页内检查（`--virtual-time-budget` 至少 120000 ms，偏小只会跑完部分检查）：

```bash
<chrome> --headless=new --disable-breakpad --disable-crash-reporter --disable-features=Crashpad \
  --virtual-time-budget=120000 --dump-dom "http://localhost:8080/?check=all" | grep -A20 'PV CHECK'
```

架构与代码入口见 [Web 模块手册](PhotoViewer.Web/AGENTS.md)。

### iOS / iPadOS

模拟器需先在 Xcode 中启动；真机需配置开发者证书和 Provisioning Profile。

| Task | 用途 |
|---|---|
| **Debug iOS Simulator (Standard / AI)** | 构建、安装并启动对应版本的模拟器应用。 |
| **Install iOS Simulator (Standard / AI)** | 仅安装已有对应版本的模拟器构建。 |
| **Debug iOS (Standard / AI)** | 构建 arm64 Release，选择真机并安装启动对应版本。 |
| **Install iOS (Standard / AI)** | 选择真机，安装已有对应版本的 Release 构建。 |
| **Install iOS Stable (Standard / AI, Release)** | 安装 `release/ios-stable/<standard\|ai>/` 中归档的稳定应用。 |
| **Refresh iOS Profile (Standard / AI)** | 通过 Xcode 分别续期两个产品的开发预配文件。 |

两个产品各自使用 `PhotoViewer.iOS/bin/<standard|ai>/` 与 `obj/<standard|ai>/`，共享工程 `PhotoViewer/` 同样按版本隔离；命令行构建、运行与发布都必须显式传 `-p:PhotoViewerEdition=standard|ai`，缺失时构建直接报错，不走默认目录。上面的 Tasks 已带该参数。`.app` 目录名与主执行文件在两端固定为 `PhotoViewer.iOS.app` / `PhotoViewer.iOS`，`CFBundleName` / `CFBundleDisplayName` 随变体为 `PhotoViewer` 或 `PhotoViewer AI`（空格；IPA 文件名仍用 `PhotoViewer-AI`），Bundle ID 分别为 `cc.xiaojh.PhotoViewer` / `cc.xiaojh.PhotoViewer.AI`，两个 App Store Connect App、签名资料和 TestFlight 轨道各自独立；两版数据根各自落在沙盒 `Documents/PhotoViewer`，随包身份隔离。

设备选项在 `.vscode/tasks.json` 的 `inputs[iosDevice]` 中维护。首次真机运行须在系统设置中信任开发者证书。

程序化验收用 `simctl` / `devicectl` 传参启动；带任一 `--pv-*` 参数即隔离验收会话，不读写用户窗口偏好。模拟器（素材先拷进沙盒 `Documents/<目录>`，参数传同名相对路径）：

```bash
xcrun simctl launch --console <udid> cc.xiaojh.PhotoViewer \
  --pv-open photo-fixtures --pv-native-photo-check photo-fixtures
```

| 参数 | 用途 |
|---|---|
| `--pv-open <目录>`、`--pv-layout-mode row\|col\|auto\|phone`、`--pv-analysis-open` | 打开沙盒目录、固定布局模式、启动即展开分析栏 |
| `--pv-native-{photo,gesture,layout,form,rating-control,input,analysis,similarity,tools,faults,edition}-check <目录>` | 各验收套件，各自要求目录内的素材 |
| `--pv-native-texture-cache-check`、`--pv-native-raw-scheduling-check`、`--pv-dino-check <文件>`、`--pv-native-batch-check <JPEG>` | 纹理缓存、RAW 调度（无需素材）、DINO 单次推理、AI 版批量吞吐 |
| `--pv-native-sheet-shots <目录>`、`--pv-native-ui-snapshots` | 设置/工具页截图检查点与阶段文件（`PhotoViewer.iOS/form-check-shots.sh` 据此截图） |
| `--pv-perf-probe <目录>`、`--pv-stress=<目录> [--pv-stress-count=N] [--pv-stress-mode=sequential\|ab\|browse] [--pv-stress-seed=N] [--pv-stress-think-ms=N]` | 分段计时探针、连翻压测 |

报告写沙盒 `Documents/PhotoViewer/`：`native-*-checks.txt`、`perf-probe.txt`、`dino-check.txt`；压测写 `acceptance/stress/logs/stress-flip.jsonl`，取回后按轮次放 `artifacts/acceptance/native-ipad-acceptance/`。压测驱动只在 Debug 或带 `-p:PhotoViewerBenchmark=true` 的构建中编译；真机任务 **Debug iOS (Standard / AI)** 构建的就是 arm64 Release，已带该参数。

真机用 `devicectl`：`xcrun devicectl device install app --device <设备> <app>` 安装后，以 `xcrun devicectl device process launch --device <设备> --console --terminate-existing <实际BundleID> <参数…>` 启动（`--console` 等进程退出，脚本里用后台进程轮询报告）；素材 `xcrun devicectl device copy to --device <设备> --domain-type appDataContainer --domain-identifier <实际BundleID> --source <本地> --destination Documents/<子目录>`，报告用同参数 `copy from` 取回。设备需解锁才能挂载 DDI。架构与代码入口见 [iOS 模块手册](PhotoViewer.iOS/AGENTS.md)。

续期 Profile 前，Xcode 须已登录 Apple ID 并注册设备（Settings → Accounts）；免费账号的 Profile 只有 7 天有效期，过期后真机构建报「在 iOS 上找不到 … 的任何可用预配配置文件」，按产品运行 **Refresh iOS Profile (Standard / AI)**，若报 `No Accounts` 则说明 Xcode 里没有可用的 Apple ID 会话，须先重新登录再续期。命令行使用 `bash Tools/RefreshIosProfile/refresh.sh --product standard|ai|both [--profile development|distribution|both]`，缺省只续期开发资料；`--dry-run` 只核对身份与命令，不创建外部资料。首次使用先配置本地 Team ID：

```bash
cp Tools/RefreshIosProfile/Local.xcconfig.sample Tools/RefreshIosProfile/Local.xcconfig
```

编辑 `Local.xcconfig` 的 `DEVELOPMENT_TEAM`；该文件已被忽略，不提交到仓库。

**内存上限 entitlement**：`PhotoViewer.iOS/Entitlements.plist` 声明 `com.apple.developer.kernel.increased-memory-limit`（免费 Apple ID 也可签进 Profile），`Tools/RefreshIosProfile/RefreshIosProfile/Entitlements.plist` 必须与它保持一致，否则续期后的 Profile 不带该能力、真机预算退回小口径。两份文件同改同验；运行时不依赖它生效，缺失时按同一逻辑自动按小预算运行。

## 验收素材

验收素材是测试输入而非构建产物，统一放在 `Fixtures/` 随版本库分发，新克隆无需再拷贝；清单、初始星级、缺件口径与 Core 契约自检命令见 [Fixtures/README.md](Fixtures/README.md)。验收报告与截图写 `artifacts/acceptance/`。

## 产物目录

`release/` 只放分发包与打包过程产物，顶层只允许 `packages/`、`ios-stable/`、`testflight/` 和 `SHA256SUMS`；验收报告、截图、日志、测试数据库、崩溃报告一律放 `artifacts/`。两者都不入库，报告/截图等出现在 `release/` 视为错误。

| 路径 | 内容 | 生命周期 |
|---|---|---|
| `release/packages/` | 历史与当前分发包，命名 `<PhotoViewer|PhotoViewer-AI>-<版本>-<平台后缀>.<msix/dmg/aab/apk/ipa/exe>` | 每个产品的每种发行载体一份，长期保留；未签名 APK 等中间产物不归档 |
| `release/ios-stable/` | 最新 iOS 稳定安装源，按版本分目录：`<standard|ai>/PhotoViewer.iOS.app` | 每次 **Publish iOS IPA** 覆盖对应版本的目录 |
| `release/testflight/` | 最近一次 TestFlight `.xcarchive`，按版本分目录：`<standard|ai>/<产品名>-<版本>-<构建号>.xcarchive` | 每次对应变体上传覆盖，各保留最新一份 |
| `release/SHA256SUMS` | 分发包校验清单 | 每次发包后由 `check-release.py --write` 重写 |
| `artifacts/acceptance/` | 各套件报告与截图；同名套件目录覆盖写，带日期目录按轮次归档 | 每平台只保留最近 2 份轮次 |
| `artifacts/diagnostics/` | 崩溃报告等诊断物 | 问题结案后删除 |
| `artifacts/scratch/` | RAW 副本、iOS 本地验证包与 TestFlight 导出目录、临时状态 | 随时可清 |

发布后运行：

```bash
python3 Tools/check-release.py --write   # 校验 release 布局并重写 SHA256SUMS
bash Tools/clean-artifacts.sh            # 预览可清理项；加 --yes 执行
```

`check-release.py` 按双产品矩阵校验平台后缀与扩展名：`-win-x64` 主发布 `.msix`、附加/历史 `.exe`，`-mac-arm64` `.dmg`，`-android-arm64` 商店 `.aab`、直接分发/历史 `.apk`，`-ios`/`-ios-arm64` `.ipa`；历史包继续接受 `-arm64` `.dmg` 与 `-android-signed` `.apk`，`-android-x86_64` 等架构后缀直接拒绝。`release/ios-stable/` 与 `release/testflight/` 按 `standard/`、`ai/` 分目录校验（旧布局仍接受并提示迁移），每个版本目录只允许一个归档。当前版本缺 Mac 或 iOS 双版本包时给出提示，不阻断其他平台尚未迁移的归档。`clean-artifacts.sh` 会清空 `artifacts/scratch/`，删除各套件目录中的数据库、烟测设置与夹具副本，把 `release/testflight/` 收敛到各版本最新归档，并将 mac/ios/android 轮次目录收敛到最近 2 份。旧布局的顶层单归档在新 `standard/`、`ai/` 归档出现前保留最新一份（仅有的 dSYM 符号材料不会被清空），出现新变体归档后才收敛掉。

`--write` 生成的校验清单统一为 UTF-8、LF 换行，路径相对 `release/`，核对在 `release/` 内进行：`cd release && shasum -a 256 -c SHA256SUMS`。

## 打包发布

版本号由根目录 `Directory.Build.props` 的 `AppVersion` / `AppBuildNumber` 统一控制，发布脚本不另行改版本；分发包位于 `release/packages/`，打包过程产物位于 `release/ios-stable/` 与 `release/testflight/`。

应用图标源图固定为 `Assets/icon-transparent.png`（透明前景，至少 1024×1024）与 `Assets/icon-background.png`（纯 2D 背景图层，至少 512×512 正方形 PNG），生成时统一规范化至标准 sRGB（IEC 61966-2.1）并为所有 PNG 产物写入标准 `sRGB` chunk。透明前景生成 Windows ICO / MSIX 与 Android API 24–25 Legacy 图标；透明前景与纯 2D 背景分层组合生成 Android API 26+ 自适应图标（`mipmap-anydpi-v26/ic_launcher.xml` 及五档密度前景/2D 边界延展背景）和 macOS/iOS 26+ 共享分层图标包（`PhotoViewer.Apple/AppIcon.icon`，构建时由两端工程分别经 `actool` 编译进 `Assets.car`）。各发布脚本在构建前自动运行 `python3 Tools/generate-app-icons.py`，需要 Pillow 10.2 或更新版本（含 LittleCMS）。手动更新后可用 `python3 Tools/generate-app-icons.py --check` 校验全部产物。

**产品名与打包命名**：用户可见的产品名标准版是 `PhotoViewer`、AI 版是 `PhotoViewer AI`（空格），用于窗口标题与菜单、macOS `.app` 目录名与 DMG 卷名、`CFBundleName` / `CFBundleDisplayName`、Android `android:label`、Windows 版本资源 `ProductName`；横线只出现在打包命名上——`release/packages/<PhotoViewer|PhotoViewer-AI>-<版本>-<平台后缀>`、Windows 程序集/EXE 名、TestFlight `.xcarchive` 名。`PhotoViewer-AI` 不得作为显示名重新出现在界面或包身份里。

Mac 采用 Developer ID 公证直发，不进入 Mac App Store。首次发布前在 Xcode 的 **Settings → Accounts → Manage Certificates** 创建带本机私钥的 **Developer ID Application** 证书，再把 App 专用密码存入本机钥匙串：

```bash
xcrun notarytool store-credentials "PhotoViewer-notary" \
    --apple-id "<Apple ID>" --team-id "<Team ID>" --password "<App 专用密码>"
```

可用 `MAC_DEVELOPER_ID_IDENTITY` 指定签名身份、`MAC_NOTARY_PROFILE` 指定其他钥匙串配置；默认自动选择首个 Developer ID Application 身份并读取 `PhotoViewer-notary`。凭据不得写入仓库。若 Apple 已返回 `Accepted`、但附加票据时网络失败，运行 `bash PhotoViewer.Mac/publish.sh --staple-only --edition <standard|ai|both>`，只重试对应变体的票据附加与验证，不重新构建或上传。

Mac 发布脚本以根 `Directory.Build.props` 的 `AppVersion` / `AppBuildNumber` 为唯一版本来源；兼容位置参数（`bash PhotoViewer.Mac/publish.sh 0.9.0`），但与之一致才继续，不一致立即报错退出，不擅自改写版本或构建号。正式发布在 `artifacts/acceptance/mac-editions/<edition>-publish.json` 保存机器可读证据：签名身份、`codesign` 校验、公证提交与状态、`stapler` 与 Gatekeeper 结果、DMG 大小与 SHA-256、只读挂载后卷内 `.app` 的扫描报告路径；公证状态非 `Accepted` 时保留 `<edition>-notarization-log.json` 并终止。发布与挂载核对都调用 `Tools/check-mac-package.py`，按 `--version` / `--build-number`（缺省读根 props）核对包目录名、`Info.plist` 身份与主程序 arm64 架构，并分别约束两版的模型、许可证与托管/原生推理资产。

只做本机预览时运行 `bash PhotoViewer.Mac/publish.sh --local [--edition standard|ai|both]`：adhoc 构建、扫描与 DMG 装载验证后结束，DMG 落在 `artifacts/scratch/mac-local-dmg/`，不签名 Developer ID、不公证、不写入 `release/packages`。单独扫描任一架包：

```bash
python3 Tools/check-mac-package.py PhotoViewer.Mac/bin/standard/Release/net10.0-macos/osx-arm64/PhotoViewer.app \
    --edition standard --output artifacts/acceptance/mac-editions/scan.json
python3 Tools/check-mac-package.py --self-test    # 正反判定自检
```

| Task | 产物与说明 |
|---|---|
| **Publish Windows Packages (Release, Standard + AI / Standard / AI)** | 默认 `-Form both`：以 MSIX 为主发布形态，同时保留便携单文件 EXE；分别归档 `PhotoViewer[-AI]-<版本>-win-x64.msix` 与 `.exe`。正式 MSIX 必须签名，脚本按实际包核对身份、版本、架构、资源、AUMID 与分版能力资产。 |
| **Publish Windows Packages (Local Check)** | 构建并扫描 MSIX 与便携 EXE，便携形态执行原生验收；产物留在 `artifacts/scratch/windows-local-publish/<standard\|ai>/`，不改正式归档。可用 `-Form msix|portable|both` 限定形态。 |
| **Scan Windows Package (Self-Test)** | `Tools/check-windows-package.py --self-test`，验证 MSIX 与单文件 EXE 的身份、资源、架构及分版资产正反判定。 |
| **Publish Android APK (Release, Standard + AI / Standard / AI)** | 构建、签名并扫描仅 arm64 的 APK，归档 `release/packages/PhotoViewer-<版本>-android-arm64.apk` 与 `PhotoViewer-AI-<版本>-android-arm64.apk`。命令行可用 `bash PhotoViewer.Android/publish-android-apk.sh --edition standard|ai|both`。 |
| **Publish Android APK (Local Check)** | 构建两版并扫描实际 APK，产物留在 `artifacts/scratch/android-local-publish/`，不写正式归档；机器可读报告在 `artifacts/acceptance/android-editions/`。 |
| **Publish Mac DMG (Release, Standard + AI)** | 默认依次构建标准版和 AI 版，核对 `.app` 身份与内容后以 Developer ID + Hardened Runtime 签名、公证并验证；分别归档 `release/packages/PhotoViewer-<版本>-mac-arm64.dmg` 与 `PhotoViewer-AI-<版本>-mac-arm64.dmg`。仅需单变体时运行 `bash PhotoViewer.Mac/publish.sh --edition standard` 或 `--edition ai`。 |
| **Publish Mac DMG (Local Adhoc Check)** | 只在本机验证：adhoc 构建、包扫描与 DMG 装载核对，产物留在 `artifacts/scratch/mac-local-dmg/`，不签名 Developer ID、不公证、不归档。 |
| **Publish iOS IPA (Release, Standard + AI)** | 默认依次构建标准版和 AI 版，扫描实际 `.app` 后归档 `release/packages/PhotoViewer-<版本>-ios.ipa` 与 `PhotoViewer-AI-<版本>-ios.ipa`，稳定安装源分版本覆盖 `release/ios-stable/<standard\|ai>/PhotoViewer.iOS.app`。仅需单变体时运行 `bash PhotoViewer.iOS/publish.sh --edition standard` 或 `--edition ai`。 |
| **Publish iOS IPA (Local Check)** | 只在本机验证：构建、扫描、生成本地直装 IPA 并核对签名，产物留在 `artifacts/scratch/ios-local-publish/`，不写 `release/packages` 与 `release/ios-stable`。 |
| **Upload iOS TestFlight (Standard) / (AI)** | 一次只为明确的一个变体归档；`release/testflight/<standard\|ai>/` 各自保留最新归档。归档后自动执行检查，再按 `ExportOptions` 的 `destination=upload` 上传 App Store Connect。 |
| **Archive iOS TestFlight (Local Only, Standard / AI)** | 分发签名归档 + 本地校验（archive + dSYM），不导出、不上传，供核对签名、entitlements 与能力条件符号。 |
| **Validate iOS TestFlight Archive (Standard / AI)** | 检查归档版本号、Bundle ID、分发签名、entitlements、dSYM 与图标，并按变体核对符号：standard 不得有 ONNX Runtime 符号，ai 必须有 `_OrtGetApiBase`；不上传。 |
| **Check iOS TestFlight Device (Standard / AI)** | 按 `--edition` 核对实际 Bundle ID、显示名与设备版本，连续 5 次冷启动并确认进程存活、无新增崩溃报告。 |
| **Scan iOS Package (Self-Test)** | `Tools/check-ios-package.py --self-test`，用真实 clang 合成包并走真实 `nm` / `otool` 核对正反判定。 |

每个 iOS App 内每次上传前递增 `AppBuildNumber`，即使 `AppVersion` 不变也不复用构建号；标准版与 AI 版是两个独立 App，构建号各自递增，可以使用相同版本号和构建号。TestFlight 上传复用 Xcode 中已登录的开发者账号，不改变 Release 真机安装所用的开发签名。iOS Release 通过 `MtouchNoSymbolStrip=true` 保留 Mono AOT 启动符号，不能为缩减体积重新开启符号剥离。首次上传前复制 `PhotoViewer.iOS/ExportOptions.AppStore.Local.sample.plist` 为同目录 `ExportOptions.AppStore.Local.plist`，填写本机 Team ID 及两个 Bundle ID 对应的描述文件；该文件已忽略，不提交。

iOS 发布脚本 `PhotoViewer.iOS/publish.sh` 以根 `Directory.Build.props` 的 `AppVersion` / `AppBuildNumber` 为唯一版本来源，兼容位置参数但必须与之一致，不一致立即报错，不擅自改写版本。它显式传 `PhotoViewerEdition=standard|ai`，构建后先用 `Tools/check-ios-package.py` 扫描实际 `.app`（身份、版本/构建号、arm64、模型/许可证/ORT 托管与原生资产、主执行文件 ORT 符号、文件大小与 SHA-256 分类），再生成**不带 IPA 顶层 `Symbols/` 的本地直装 IPA**：只重打包 IPA 容器，不 strip、不重签 `.app`、不改 AOT；`Symbols/` 移存到 `bin/<edition>/…/publish/Symbols`，dSYM 留在同一目录继续可用于符号化。机器可读证据在 `artifacts/acceptance/ios-editions/<edition>[-local]-publish.json`。定位产物只认当前 `bin/<edition>/Release/net10.0-ios/ios-arm64/` 下的 `.app` 与 `publish/PhotoViewer.iOS.ipa`，不扫描其他 RID、Debug 或陈旧目录，缺失即报错。

`publish-testflight.sh` 必须显式给 `--edition standard|ai`：缺省或传 `both` 直接报错，每次只归档并上传一个 App。默认流程是分发签名归档、`validate-testflight-archive.sh --edition …` 校验，再按 `ExportOptions` 的 `destination=upload` 上传对应的 App Store Connect App（复用 Xcode 已登录账号）；`--archive-only` 在归档与校验后结束，不导出、不上传。新归档先构建在 `<standard|ai>/.staging-<构建号>/` 下的同名 `.xcarchive`（校验仍按正式命名规则），通过后才置换正式路径并收敛旧归档；构建或校验失败时保留上一份归档、清掉本次临时产物。脚本不改版本号、不创建签名资料；导出目录落在 `artifacts/scratch/ios-testflight-export/`。两个产品分别上传属于需要本机凭据的独立操作，本仓库的脚本验证不代替真实渠道验收。

单独扫描任一架包（`.app` 或 `.ipa`）：

```bash
python3 Tools/check-ios-package.py PhotoViewer.iOS/bin/standard/Release/net10.0-ios/ios-arm64/PhotoViewer.iOS.app \
    --edition standard --output artifacts/acceptance/ios-editions/standard-scan.json
python3 Tools/check-ios-package.py --self-test    # 正反判定自检
```

Windows 发布脚本 `PhotoViewer.Windows/publish-win-x64-singlefile.ps1 -Edition standard|ai|both [-Form msix|portable|both] [-Local]` 默认同时构建两种形态，MSIX 是主发布形态，便携 EXE 是附加形态。脚本自动定位 Visual Studio 官方 Release x64 CRT，自定义构建环境可传 `-VCRedistDirectory`；正式 MSIX 用 `-CertificatePath/-CertificatePassword` 或 `-CertificateThumbprint` 签名，缺签名参数直接失败，本地验证可用 `-Local` 或 `-AllowUnsigned`。`-OutputDirectory` 指定输出根目录，缺省本地验证输出到 `artifacts/scratch/windows-local-publish/`，正式归档写入 `release/packages/`。MSIX 与便携 EXE 的发布件都是不含端内验收/探针代码的纯 Release；MSIX 扫描实际清单、BlockMap、签名、PFN/AUMID、主程序集元数据、资源与分版资产，便携 EXE 扫描 bundle 与嵌入资源，并在同配置、同发行版且带 `-p:PhotoViewerAcceptance=true` 的临时验证构建上，于原名/中文空格路径改名副本的独立空缓存中执行原生验收，检查通过后清理临时构建。所有请求的形态通过后才归档，本地验证不写 `release/`。报告与绑定产物 SHA-256 的 `deployment.json` 位于 `artifacts/acceptance/windows-editions/<轮次>/<edition>/`；双 MSIX 安装、同时运行、更新和卸载另在 Windows 真实环境验收，脚本不安装包。CRT 来源须符合 [微软再分发许可](https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution#visual-c-runtime-files)。

Android 首次发布前，在对应宿主执行：

```powershell
# Windows
PhotoViewer.Android/setup-android-signing.ps1
```

```bash
# macOS
bash PhotoViewer.Android/setup-android-signing.sh
```

签名配置写入被忽略的 `signing.json`。iOS IPA 仅能安装到签名与预配允许的设备；重新安装归档稳定版本使用 **Install iOS Stable (Standard / AI, Release)**（按变体读取 `release/ios-stable/<standard|ai>/PhotoViewer.iOS.app`）。

## 维护工具

.NET 诊断与契约工具的工程文件显式绑定 AI 版共享 Core（`PhotoViewerEdition=ai`，并经 `ProjectReference` 的 `AdditionalProperties` 透传；`Directory.Build.props` 据此隔离共享工程 `bin/ai/`、`obj/ai/`），需要对照标准版时在命令上加 `-p:PhotoViewerEdition=standard` 覆盖。`Tools/ColorTestTool` 含 DINO 输入对拍，默认 AI 版。`Tools/CoreContractCheck` 常规运行为整库契约自检、不带子命令，双版各跑一次：

```bash
dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=standard
dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=ai
```

### RAW 调色原生引擎验收

`PhotoViewer.RawDevelop.Native/rawmakase` 是锁定提交 `c98f08f` 的受控 Fork，`pvrawdevelop` 是其窄 C ABI。macOS 先构建含人为 panic 入口的验收库，再以仓库 ARW 或外部 CC0 RAW 运行 .NET 端到端检查；外部 RAW 与验收输出只放 `artifacts/`，不入库：

```bash
cargo build --manifest-path PhotoViewer.RawDevelop.Native/pvrawdevelop/Cargo.toml --features test-panic
dotnet run --project Tools/RawDevelopNativeCheck -c Release -- \
  PhotoViewer.RawDevelop.Native/pvrawdevelop/target/debug/libpvrawdevelop.dylib \
  Fixtures/raw/A7C01489.ARW artifacts/acceptance/rawdevelop-m2
cargo test --manifest-path PhotoViewer.RawDevelop.Native/rawmakase/Cargo.toml --locked --release --test color
```

工具覆盖 panic 隔离、F16 线性输出、CPU/GPU 像素差、热滑块时延、JPEG/16-bit TIFF、句柄释放与 Apple `phys_footprint`。Windows 需在本机以 `gpu-dx12` 重新构建并执行对应 DLL 验收，不能用 macOS 结果代替 DX12 准入。

### 设计令牌与几何

`Design/tokens.json` 是设计数值的唯一来源；生成的 C# / Web 令牌文件不得手改：

```bash
python3 Tools/generate-design-tokens.py
python3 Tools/generate-design-tokens.py --check
node PhotoViewer.Web/tools/export-geometry.mjs --profile mac --out /tmp/web-geometry.json
python3 Tools/compare-layout-geometry.py /tmp/web-geometry.json artifacts/acceptance/native-p2-acceptance/native-layout-geometry.txt
```

### 语义图标

`Design/icons.json` 是 Apple / Windows / Android / Web 图标语义与固定上游版本的唯一来源；Windows、Android 与 Web 共用同一份 Fluent 归一字体，生成的共享码位表和字体子集不得手改。生成与覆盖检查需要 Python fontTools；Web WOFF2 转换另需要 brotli：

```bash
python3 Tools/generate-icons.py                    # 复用已入库字体，生成码位表与 Apple / Fluent 对比报告
python3 Tools/generate-icons.py --check            # 校验码位、字体摘要、统一倍率、原始设计锚点、许可证与生成物
python3 Tools/generate-icons.py --refresh          # 指定 macOS：重新量测 SF 并重建 Fluent
python3 Tools/generate-icons.py --rebuild-fluent --no-apple # 映射不变时用已入库的 SF 量测重建 Fluent
python3 PhotoViewer.Web/tools/subset-icons.py       # 生成 Web 语义码位表与 Regular / Filled WOFF2
python3 PhotoViewer.Web/tools/subset-icons.py --check # 校验 Web 生成物与字体码位覆盖
```

报告写入 `artifacts/acceptance/icon-catalog/index.html`，macOS 上包含 Apple 系统实际渲染。升级图标上游时先修改清单中的固定提交，再刷新并复核全部视觉变化；Windows / Android 发布扫描会检查随包字体与许可证。

### 在 macOS 类型检查 Windows 壳

WinUI XAML 编译器只能在 Windows 上运行。跨平台修改后可先检查 C# 类型，但不能代替 Windows 本机构建和运行；标准版与 AI 版各编译一次：

```bash
dotnet msbuild Tools/WindowsTypeCheck/WindowsTypeCheck.csproj -restore -t:Compile -v:m -p:PhotoViewerEdition=standard
dotnet msbuild Tools/WindowsTypeCheck/WindowsTypeCheck.csproj -restore -t:Compile -v:m -p:PhotoViewerEdition=ai
```

### Windows HEVC 解码库

`PhotoViewer.Windows/NativeLibs/win-x64/pvhevc.dll`（静态链接「仅 HEVC 解码器」LGPL FFmpeg）已入库；更换 FFmpeg 版本或工具链后用 MSYS2 CLANG64 重建 `PhotoViewer.Windows/build-native-windows-hevc.ps1`，并把 `pvhevc.dll` 与 `pvhevc.txt` 一起更新。
重建后在 `Tools/HeifTileBench/` 目录执行 `python pvhevc_check.py`（逐瓦片对照 `heif_tile_extract.py` 的 Annex-B 产物与耗时）复核二进制；托管侧容器解析与 YUV 转换的对照验证用 `Tools/HeifFastDecodeTest`（`selftest`/`read`/`smoke`/`probe`/`parse`/`extract`/`validate`/`e2e`/`bench`）。改动 HEIF 色彩链、F16 几何或 libheif 码值归一化后至少跑：

```bash
dotnet run --project Tools/HeifFastDecodeTest -c Release -- selftest # 容器契约、共享转换调度上限、多幅并发与串行全像素一致性
dotnet run --project Tools/HeifFastDecodeTest -c Release -- e2e     # 快速路径 vs libheif 回落逐色块 + 48 位通道 + 自建 12 位暗平面码值范围
dotnet run --project Tools/HeifFastDecodeTest -c Release -- smoke   # 容器/色彩支持面与转换器口径
dotnet run --project Tools/HeifFastDecodeTest -c Release -- read    # 文件读取、取消、长度变化与单缓冲分配
```


### 色彩转换回归

改动 `ColorEngine` 时运行共享色彩契约与串行参考对照；后者无参覆盖查表和通用分带路径，`-- general` / `-- lut` 可单跑。大图计时包含池化租借与转换，不包含解码或呈现；两端原生色彩检查仍需分别运行。

```bash
dotnet run --project Tools/ColorTestTool -c Release
dotnet run --project Tools/ColorEngineLutCheck -c Release
```

### EXIF 字段名称

- 英文名称先用 MetadataExtractor，未知字段由 `PhotoViewer/Core/Exif/ExifToolTags.Generated.cs` 补充；重新生成：`python3 Tools/generate-exiftool-tags.py`。
- 中文翻译在 `PhotoViewer/Core/Exif/ExifChinese.Generated.cs`；重新生成：`python3 Tools/generate-chinese-template.py`。
- 两个生成文件都不要手改。人工覆盖分别放在 `ExifToolTags.cs` 的 `_overrideTables`、`ExifChinese.cs` 的 `_overrideNames`；中文键使用英文覆盖后的最终字段名。

### DINOv3 ONNX 模型

`PhotoViewer/Assets/Models/dinov3_vits16.onnx` 受 **Meta DINOv3 License** 约束，不入库；开发者在本地生成。导出脚本在独立仓 [PhotoViewer-Training](https://github.com/XiaoJHcc/PhotoViewer-Training)，按约定检出到本仓 `Training/`（主库忽略）：

```bash
git clone https://github.com/XiaoJHcc/PhotoViewer-Training.git Training
```

原始权重可从需授权的 HuggingFace `facebook/dinov3-vits16-pretrain-lvd1689m` 或 ModelScope 镜像获取。

准备 Python 环境中的 `torch transformers onnx onnxruntime onnxscript`，然后导出并校验：

```bash
python Training/onnx/export_dinov3_onnx.py \
    --model-id <本地权重目录或HF模型ID> \
    --output PhotoViewer/Assets/Models/dinov3_vits16.onnx
python Training/onnx/verify_onnx_parity.py \
    --model-id <同上> \
    --onnx PhotoViewer/Assets/Models/dinov3_vits16.onnx
```

模型权重内嵌在同一个 ONNX 文件中（`external_data=False`）；一致性校验要求 `cos_mean ≥ 0.999`。四端标准版不打包模型或推理运行时；AI 版随包附 `Assets/Models/DINOv3-LICENSE.md`，发布扫描严格核对固定导出的字节数与 SHA-256，模型缺失或不符即停止发布。Windows AI 普通开发构建允许模型缺失，只有相关入口与验收会报缺少模型；发布不允许此状态。Windows 目前保持其既有发布模型的 `b1579…` 导出，其他三端新版扫描器使用 `bcba…` 导出，精确值与跨端统一前的数值核对边界见 [模型契约](Plans/distribution-package-size-optimization-plan.md#12-当前模型契约)；不得只凭相同文件名或 ModelId 替换模型。
