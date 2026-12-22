# AGENTS.md — Tools

> 本文件是 `Tools/` 的入口索引：工具逐个登记用途，约束只保留长期有效的规则；执行细节按需读脚本头注释与 `DEV.md`。

## 定位与上游链接

`Tools/` 承载诊断、契约自检、代码与设计令牌生成、发包扫描校验工具，服务于四端产品、共享 Core 与设计规范。

常用执行命令、子命令与前置环境见 [../DEV.md#维护工具](../DEV.md#维护工具)，验收素材与夹具约定见 [../Fixtures/README.md](../Fixtures/README.md)。

## .NET 诊断与契约工具工程

| 工程 | 用途 |
|---|---|
| [ColorEngineLutCheck/](ColorEngineLutCheck/) | 对照串行 skcms 逐字节校验查表与通用色域转换 |
| [ColorTestTool/](ColorTestTool/) | 共享色彩契约：跨色域、F16 几何与 JPEG 色域推断 |
| [CoreContractCheck/](CoreContractCheck/) | 存储/XMP/评级/身份匹配/设置/布局/RAW 调色会话与调色 VM 契约、sidecar 写后主屏刷新与分层/端口边界自检，含启动装配完整性与冻结、冻结后真实门面保持旧实例、布局口径写入冻结、日志与内存事件流滚动、共享层 `Console.Write*` 零残留门禁；只写临时目录，平台端口逐个显式注入测试替身（不依赖前置用例副作用） |
| [CvDebugTool/](CvDebugTool/) | CV 网格离线诊断：锐度图、抖动矢量场与判定报告 |
| [ExifTestTool/](ExifTestTool/) | EXIF 全量提取对照与 RAW 指纹、加速度计诊断 |
| [HeifFastDecodeTest/](HeifFastDecodeTest/) | HEIF 容器、YUV 转换与快速解码数值/性能验收 |
| [HeifTileBench/](HeifTileBench/) | HEIF 网格瓦片抽取与 pvhevc.dll 逐字节/耗时对照 |
| [RawDecodeTool/](RawDecodeTool/) | macOS ImageIO 上 RAW 全尺寸/缩略图解码与方向校验 |
| [RawDevelopNativeCheck/](RawDevelopNativeCheck/) | libpvrawdevelop C ABI 运行时验收（panic 隔离、GPU/CPU 三规格渲染一致性、热滑块时延与 ON_GPU、JPEG/TIFF 导出、销毁顺序与 phys_footprint、XMP sidecar 闭环、B1 生产 `IRawDevelopEngine` 托管引擎闭环、B2 `RawDevelopSession` 与窗口 VM 生产闭环） |
| [RefreshIosProfile/](RefreshIosProfile/) | 续期/导出 iOS 描述文件并核对 Bundle ID 与 entitlement |
| [SettingsDefaultsCheck/](SettingsDefaultsCheck/) | 设置默认值、schema 往返与 draft 不落盘自检 |
| [WindowsTypeCheck/](WindowsTypeCheck/) | 在 macOS 上编译检查 Windows 壳 C# 类型 |

## Python / Shell / Swift 脚本

| 脚本 | 用途 |
|---|---|
| [check-android-package.py](check-android-package.py) | APK 双版本契约、ABI、身份与文件清单扫描 |
| [check-ios-package.py](check-ios-package.py) | .app/.ipa 双版本能力边界与 ONNX 符号扫描 |
| [check-mac-package.py](check-mac-package.py) | macOS .app 双版本资产、原生库与身份契约扫描 |
| [check-release.py](check-release.py) | 校验 release/ 布局并生成 SHA256SUMS |
| [check-ui-ssot.py](check-ui-ssot.py) | 主屏 UI 单一信源与卫生静态门禁（令牌/平台表/文档引用/内联数值/历史标号），含 `--self-test` |
| [check-windows-package.py](check-windows-package.py) | MSIX/单文件 EXE 身份、载荷与分版资产扫描 |
| [clean-artifacts.sh](clean-artifacts.sh) | 预览/清理可再生产物与过期归档（--yes 执行） |
| [compare-layout-geometry.py](compare-layout-geometry.py) | 比对 Web JSON 与 macOS 文本的窗口几何差异 |
| [generate-app-icons.py](generate-app-icons.py) | Assets/ 双源图生成四端应用图标，--check 校验，发布前自动执行 |
| [generate-chinese-template.py](generate-chinese-template.py) | 由 ExifTool 源码生成 EXIF 中文名模板 |
| [generate-design-tokens.py](generate-design-tokens.py) | Design/tokens.json 生成 C# 与 Web 令牌，--check 校验 |
| [generate-exiftool-tags.py](generate-exiftool-tags.py) | 由 ExifTool 源码生成 tag 名称映射 C# |
| [generate-exiftool-values.py](generate-exiftool-values.py) | 生成 Makernote 数值到可读名称映射 C# |
| [generate-icons.py](generate-icons.py) | Design/icons.json 生成码位表、字体子集与对比报告 |
| [generate-native-color-fixtures.py](generate-native-color-fixtures.py) | 用本机 ICC 生成色彩/方向回归图 |
| [generate-sony-cipher-tags.py](generate-sony-cipher-tags.py) | Sony.pm 生成加密 MakerNote 偏移映射 C# |
| [render-apple-symbols.swift](render-apple-symbols.swift) | 渲染 SF Symbols 并量测锚点（macOS） |
| [patch_token_design.ipynb](patch_token_design.ipynb) | DINO patch token 语义与量化损失 PoC |

## 约束

- 生成产物由脚本整份重建，人工调整写入源 JSON 或 override 表。
- 发布扫描器保留 `--self-test`，改动检查规则后先自测再扫真实包。
- 依赖保持单向：工具引用产品源码，产品工程不引用 `Tools/`。
- 自检只操作系统临时目录与 `Fixtures/`，验收证据写入 `artifacts/`。
- 新增工程或脚本时同步登记本索引，用途保持一行。
