# PhotoViewer.Heif — libheif 色彩解码共享源（B4）

> **B4 层**纯源文件目录，**不是独立程序集**。由 [PhotoViewer.Windows](../PhotoViewer.Windows/AGENTS.md)、[PhotoViewer.Android](../PhotoViewer.Android/AGENTS.md) 与
> [Tools/HeifFastDecodeTest](../Tools/AGENTS.md)（及 `Tools/WindowsTypeCheck`）用 `Compile Include` 显式链接；Apple 头（Mac/iOS）不链接，走 ImageIO。实现 B1 端口 `Core.Decoding.ILibHeifFallbackDecoder`。

上游规范：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md)（ARCH-04） · [04-decode-cache.md](../Design/backend/04-decode-cache.md)

`namespace PhotoViewer.Heif`；只依赖 `PhotoViewer`（Core）、`LibHeifSharp` 与 `SkiaSharp`，不得出现任何平台类型（WinUI/AndroidX/AppKit）。

| 文件 | 职责 |
|---|---|
| [LibHeifColorDecoder.cs](LibHeifColorDecoder.cs) | `internal sealed` 软解出口：实现 B1 `ILibHeifFallbackDecoder`（端口把编码 + 色彩空间映射到产物口径），声明→标签→`ColorEngine` 转换；静态 `Decode`/`InspectColor` 与测试辅助入口保留给验证工具。 |

## 解码口径

- **色彩**：读容器真实声明，ICC 优先、其次 `nclx`；共享标签表达不了的组合（BT.2020、BT.709/伽马 2.2/2.8）用 skcms 换算，不自造矩阵。
- **位深**：8 位源走交错 RGB24 → BGRA32；10/12 位源请求 `InterleavedRgb48LE` → 源空间半浮点码值，不先量化到 8 位。
- **HDR**：PQ/HLG 与其余原色/传递特性如实拒绝，不做 tone map；失败原因随本次解码结果对象返回，并发请求诊断互不干扰。
- **几何**：产物已是显示朝向（`Orientation` 恒 1），`SourceWidth/SourceHeight` 为全幅变换后尺寸；代理缩放保留，不按 EXIF 猜方向。

## 出口口径与边界

`LibHeifOutput` 决定产物：`Bgra32Srgb`（缩略图/分析）、`RgbaF16ScRgb`（Windows 主图线性表面）、`Rgba8Srgb` / `Rgba8DisplayP3`（Android 8 位展示档）。

- 不是解码器入口：`IHeifDecoder` 实现（快速路径、`thmb` 项、并发许可）留在平台头工程；这里实现 B1 `ILibHeifFallbackDecoder` 端口，只管交给 libheif 之后的色彩与位深。
- 端口口径：`Bgra32` + sRGB、`RgbaF16` + `LinearSrgb`、`Rgba8` + sRGB / Display P3；其余编码与色彩空间组合抛参数异常。生产回落（Windows 主图/缩略图、Android 主图/缩略图、验证工具）经端口实例取 `HeifDecodeResult`，失败原因随本次结果返回。
- 产物方向恒为 1（libheif 已应用 `irot`/`imir`）：链接本模块的 `IHeifDecoder` 声明 `OutputPreRotated = true`，`ThumbnailService`/`BitmapLoader` 按最终朝向直接使用。
- 不扩 HDR；产物不透明，不做 alpha 预乘或透传；Android 系统 HEIF 解码不在本模块支持面内。
- 新增色彩标签或原色/传递函数只改这一处；验证入口 `Tools/HeifFastDecodeTest e2e`，Windows 解码库见 [DEV.md](../DEV.md#windows-hevc-解码库)。
