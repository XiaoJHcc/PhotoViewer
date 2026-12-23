# Core/Imaging — 像素载体、色彩标签与纯几何（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Imaging`（B0 基础原语）。定义平台中立像素载体、正交色彩标签、尺寸档/适应框、方向映射、预设缩放与纯字节像素置换。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-01）
- 上游规范：[Design/backend/04-decode-cache.md](../../../Design/backend/04-decode-cache.md)（DEC-01/03）

## 依赖与消费边界

- **依赖**：零内部依赖汇点（仅依赖 BCL）。
- **主要消费方**：B1 `Core.Memory`、`Core.Color`、`Core.Decoding`；B2 `Core.Library`、`Core.Image`、`Core.AI`；B3 `ViewModels.Main`、`ViewModels.Analysis`；B4 `PhotoViewer.Apple`、四端原生壳；`Tools/`。
- **硬边界**：零 I/O（容器方向直读与 JPEG 尺寸嗅探归 B1 `Core.Decoding`）；不引用 `Core.Memory`（缓冲池策略归 B1 `ImageBufferPool`）；不引用 `Core.Color`（色彩转换归 B1 `ColorEngine`）。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [DecodedImage.cs](DecodedImage.cs) | `PixelEncoding`、`DecodedImage` | 平台中立像素载体：编码、色彩标签、源尺寸、方向、ICC 与引用计数租约；释放时经注入回调归还缓冲。 |
| [ImageColorSpace.cs](ImageColorSpace.cs) | `ImageColorSpace` | 与像素编码正交的色彩标签：`Legacy` / `Srgb` / `DisplayP3` / `AdobeRgb` / `LinearSrgb` / `Icc`。 |
| [PixelTransform.cs](PixelTransform.cs) | `PixelTransform` | 纯字节像素置换（90° 整数倍旋转 + 水平镜像、`Rgb24` → `Bgra32`），零分配且不解释色彩。 |
| [ImageSizeClass.cs](ImageSizeClass.cs) | `ImageSizeClass` | `Thumb` / `Proxy` / `Full` 尺寸档枚举，统一缓存键与编码协商维度。 |
| [DecodeSizeHint.cs](DecodeSizeHint.cs) | `DecodeSizeHint` | `Full` / `ProxyTo` / `ProxyFit` 解码尺寸提示，统一归一为 `ProxyDecodeTarget`。 |
| [ProxyFitBox.cs](ProxyFitBox.cs) | `ProxyFitBox`、`ProxyDecodeTarget` | 按单图显示朝向解析长边与 3:2 适屏像素估算（封顶 3300 万像素）。 |
| [ImageOrientationInfo.cs](ImageOrientationInfo.cs) | `ImageOrientationInfo` | 统一合并 HEIF 旋转变换与 EXIF 方向码，给出显示朝向几何与传感器原始尺寸。 |
| [ImageOrientationMapping.cs](ImageOrientationMapping.cs) | `ImageOrientationMapping` | EXIF 方向码 1–8 到显示旋转/镜像及显示坐标→容器坐标反映射的唯一映射表。 |
| [ZoomPresets.cs](ZoomPresets.cs) | `ZoomPresets` | 内置固定预设缩放档位查询（取上/下最近一档，越出端点返回 null）。 |

## 本模块硬约束

- **零缓冲策略**：`DecodedImage` 只接收已租借缓冲与归还回调，不感知缓冲池实现。
- **归还先于清引用**：最后一份租约归零时，必须先将原缓冲交还归还回调，再清空 `Pixels` 引用。
- **纯字节置换**：`PixelTransform` 只搬运像素字节，F16 扩展色域（负值 / 大于 1）与预乘 alpha 位模式必须原样保留。
- **方向单源与色彩正交**：方向码映射唯一归口 `ImageOrientationMapping`，下游不得各自建表；`ImageColorSpace` 只声明语义，色彩映射归 B1 `Core.Color`。
