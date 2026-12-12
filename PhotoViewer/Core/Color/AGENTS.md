# Core/Color — 色彩空间映射与像素转换（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Color`。负责将 `ImageColorSpace` 与 ICC 配置文件映射为 `SKColorSpace`，解析 JPEG 容器色彩元数据，并提供基于 skcms 的可取消像素色彩转换；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[04-decode-cache.md](../../../Design/backend/04-decode-cache.md)（DEC-02）、[architecture.md §5.6](../../../Design/architecture.md#56-macos-原生看图链路) 与 [DEV.md#色彩转换回归](../../../DEV.md#色彩转换回归)。

## 依赖与消费边界

- **依赖**：B0 `Core.Diagnostics`、`Core.Imaging`；B1 `Core.Memory`。
- **主要消费方**：B1 `Core.Decoding`（含 `.Heif`）；B2 `Core.Image`、`Core.AI`；B3 `ViewModels.Analysis`；B4 四端头工程、`PhotoViewer.Apple`、`PhotoViewer.Heif`。
- **硬边界**：禁止依赖 B2/B3/B4；严禁反向依赖 `Core.Decoding`（同层单向：Decoding → Color），方向置换与解码调度不进入本模块。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [SkColorSpaces.cs](SkColorSpaces.cs) | `ImageColorSpace` + ICC → `SKColorSpace` 唯一映射；常用空间实例共享，ICC 空间每次新建并经 `Handle` 确定性释放。 |
| [JpegColorMetadata.cs](JpegColorMetadata.cs) | JPEG 容器色彩元数据解析：扫描标记段拼接并校验 APP2 ICC，读取 APP1 EXIF `ColorSpace`/`InteropIndex`（`R03`）。 |
| [ColorEngine.cs](ColorEngine.cs) | skcms 像素转换：F16/scRGB、sRGB8 分析口径、Display P3 与展示编码还原；按行带并行执行并支持取消。 |

## 本模块硬约束

- **Legacy 等价性**：`Legacy` 表示容器未标记、按 sRGB 解释，与 `Srgb` 数值等价（8 位转换逐字节一致），确保 DINO/CV 特征不漂移。
- **线性计算隔离**：线性 scRGB/F16 必须搭配线性色彩标签，线性运算全部在自有缓冲完成，禁止经过 Skia 画布以免分量被钳制到 `[0, 1]`。
- **JPEG 判定单源**：JPEG 色域只由 `JpegColorMetadata` 从容器标记判定（Skia `ToProfile()` 恒为空且取不到原始 ICC 字节）。
- **租约与所有权**：转换返回调用方新租约，不转移输入缓冲所有权；源租约在 `finally` 归还，源图像已释放时显式抛 `ObjectDisposedException`。
- **行带取消回收**：取消令牌按行带检查；取消时保持源像素不变，已租目标缓冲与源租约全部回收，默认令牌下输出与单线程逐像素一致。
