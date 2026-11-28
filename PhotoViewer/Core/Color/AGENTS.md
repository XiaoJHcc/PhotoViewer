# Core/Color — 色彩解释与转换

`namespace PhotoViewer.Core.Color`；无 UI 框架引用。原生主图流程见[架构文档](../../../Design/architecture.md) §5.6。

| 文件 | 职责 |
|---|---|
| [ImageColorSpace.cs](ImageColorSpace.cs) | 与像素编码正交的色彩标签：`Legacy`/sRGB/Display P3/Adobe RGB/Linear sRGB/ICC。 |
| [SkColorSpaces.cs](SkColorSpaces.cs) | `ImageColorSpace` + ICC → `SKColorSpace` 的唯一映射；常用空间共享，ICC 每次新建并按句柄释放。 |
| [JpegColorMetadata.cs](JpegColorMetadata.cs) | JPEG 容器色彩元数据：只扫标记段拼回 APP2 ICC 并校验，读 APP1 EXIF `ColorSpace`/`R0x`。 |
| [ColorEngine.cs](ColorEngine.cs) | skcms 转换：F16/scRGB、sRGB8 分析口径、Display P3 与展示编码回写；按行带并行、可取消。 |

## 硬约束

- `Legacy` 表示未标记、按 sRGB 解释，与 `Srgb` 数值等价（8 位转换逐字节不变），DINO/CV 旧像素不漂移。
- 线性 scRGB/F16 必须搭配线性色彩标签；线性运算在自有缓冲完成，不经 Skia 画布。
- JPEG 色域只由 `JpegColorMetadata` 从容器元数据判定：Skia 的 `ToProfile()` 恒为空，取不到 ICC 原始字节。
- 转换返回调用方租约，输入所有权不转移；源租约在 `finally` 归还，源已释放抛 `ObjectDisposedException`。
- 取消按行带检查：源像素不变，源租约与已租目标缓冲全部回收，默认令牌下像素与行为不变。

验证工具与色彩回归清单见 [DEV.md](../../../DEV.md#色彩转换回归)。
