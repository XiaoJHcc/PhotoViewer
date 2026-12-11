# Core/Imaging — 像素载体与纯几何（B0）

`namespace PhotoViewer.Core.Imaging`；零依赖任何上层 Core 命名空间（不含缓冲池、色彩引擎与解码器），可被 B1–B4 直接消费。

| 文件 | 职责 |
|---|---|
| [DecodedImage.cs](DecodedImage.cs) | 平台中立像素载体：编码、色彩标签、源尺寸、方向、ICC 与引用租约；池化产物经构造注入的归还回调返还缓冲池。 |
| [ImageColorSpace.cs](ImageColorSpace.cs) | 与像素编码正交的色彩标签：`Legacy`/sRGB/Display P3/Adobe RGB/Linear sRGB/ICC。 |
| [PixelTransform.cs](PixelTransform.cs) | 纯像素置换：90° 整数倍旋转 + 水平镜像、Rgb24 → Bgra32；只搬字节，不分配缓冲、不做色彩解释。 |
| [ImageSizeClass.cs](ImageSizeClass.cs) | Thumb / Proxy / Full 尺寸档，统一缓存键的一维。 |
| [DecodeSizeHint.cs](DecodeSizeHint.cs) | Full、ProxyTo(maxLongEdge) 或 ProxyFit(ProxyFitBox) 尺寸档提示，统一归一为 `ProxyDecodeTarget`。 |
| [ProxyFitBox.cs](ProxyFitBox.cs) | 代理适应区像素框与解码目标：按单图显示朝向解析长边、3:2 适屏像素估算（封顶 3300 万）。 |
| [ImageOrientationInfo.cs](ImageOrientationInfo.cs) | 统一 HEIF 旋转与 EXIF 方向的显示几何及传感器原始尺寸。 |
| [ImageOrientationMapping.cs](ImageOrientationMapping.cs) | 容器方向码→显示旋转/镜像，及显示点→容器点的唯一映射。 |
| [ZoomPresets.cs](ZoomPresets.cs) | 预设缩放档位查询：取上/下最近一档，端点返回 null。 |
| [JpegDimensionReader.cs](JpegDimensionReader.cs) | 字节级 JPEG SOF 解析真实宽高。 |
| [HeifOrientationReader.cs](HeifOrientationReader.cs) | 直读 HEIF 主项 irot 的方向兜底。 |

## 硬约束

- **零缓冲策略**：像素载体只接收已租用的缓冲与归还回调；租用/归还口径由 B1 `ImageBufferPool` 决定，本命名空间不引用 `Core.Memory`。
- **归还先于清引用**：最后一份租约归零时先把原缓冲交给归还回调，再把 `Pixels` 置空。
- **纯置换**：方向/字节序变换只搬字节；F16 扩展色域（负值 / 大于一）与预乘 alpha 位模式原样保留。
- **方向单源**：方向码→旋转/镜像只由 `ImageOrientationMapping` 解释，其它模块不各自建表。
- **色彩标签正交**：`ImageColorSpace` 只声明解释方式，映射到具体色彩空间由 B1 `Core.Color` 承担。
