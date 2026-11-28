# PhotoViewer.Android.Backdrop — Backdrop 液态玻璃移植库

> 独立 `net10.0-android` 类库（最低 API 24），只承载 [Kyant0/AndroidLiquidGlass](https://github.com/Kyant0/AndroidLiquidGlass)（Backdrop）
> 与其依赖 [Shapes](https://github.com/Kyant0/Shapes) 向 Android Views 的移植，**不引用任何 PhotoViewer 工程**，不含令牌、几何、产品组件与产品逻辑。
> 头工程以 `ProjectReference` 引用本库；`Properties/AndroidManifest.xml` 是最小 Android 库清单，供 Release AAR 打包。

接入与绘制顺序见 [usage.md](usage.md)；头工程接线见 [PhotoViewer.Android/AGENTS.md](../PhotoViewer.Android/AGENTS.md)。
产品材质参数见 [Design/platforms.md](../Design/platforms.md)；构建与真机验收见 [DEV.md](../DEV.md#android)。

## 上游锁定

| 项 | 值 |
|---|---|
| 上游仓库 | `https://github.com/Kyant0/AndroidLiquidGlass` |
| 锁定提交 | `eb4a0ea2e17542ea28c2e71088f7dd9acf77aad5` |
| 上游版本 | `io.github.kyant0:backdrop:2.0.1`（`backdrop/build.gradle.kts` 的 `coordinates`） |
| 形状仓库 | `https://github.com/Kyant0/Shapes`，`1.2.1`（标签 `ad83e4ad9ca6219cb0091fdc75d9b349865bf12b`） |
| 许可 | Apache-2.0（Copyright 2025 / 2026 Kyant）；`LICENSE` 与上游逐字节相同，归属见 `NOTICE` |
| 上游最低 API | Backdrop `minSdk = 21`；本模块按产品口径取 24 |

## 逐文件映射

> 上游路径相对各仓库根：`b/`=`backdrop/src/commonMain/kotlin/com/kyant/backdrop/`，`ba/`=`backdrop/src/androidMain/kotlin/com/kyant/backdrop/`；
> `a/`=`app/src/commonMain/kotlin/com/kyant/backdrop/catalog/`，`s/`=`shapes/src/commonMain/kotlin/com/kyant/shapes/`。

| 上游 | 本模块 | 移植要点 |
|---|---|---|
| `ba/Platform.kt` | [BackdropCapabilities.cs](BackdropCapabilities.cs) | API 31/33 判定照搬，另加分级与诊断 |
| `b/Backdrop.kt` | [IBackdrop.cs](IBackdrop.cs) | 取样源抽象；层变换移入 DrawContext |
| `b/Backdrop.kt`（入参） | [BackdropDrawContext.cs](BackdropDrawContext.cs) | 密度、尺寸、窗口原点与层变换 |
| `b/backdrops/EmptyBackdrop.kt` | [EmptyBackdrop.cs](EmptyBackdrop.cs) | 空取样源 |
| `b/backdrops/LayerBackdrop.kt` | [LayerBackdrop.cs](LayerBackdrop.cs) | 单层取样；原点差 + 逆变换；只持源节点 |
| `b/backdrops/CombinedBackdrop.kt` | [CombinedBackdrop.cs](CombinedBackdrop.cs) | 多源按序合成；不持节点 |
| `b/backdrops/LayerBackdropModifier.kt` | [LayerBackdropLayout.cs](LayerBackdropLayout.cs) | 子树录进 RenderNode 后同节点上屏 |
| `b/BackdropEffectScope.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs) | 效果链与 padding；每消费者一份 |
| `b/BackdropEffectScope.kt`（build） | [BackdropEffect.cs](BackdropEffect.cs) | 不可变快照，携带效果层所有者 |
| `b/effects/Blur.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs)（Blur） | 链式模糊；padding 提升条件照搬 |
| `b/effects/ColorFilter.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs)（ColorControls） | 色彩矩阵常量照搬 |
| `b/effects/Lens.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs)（Lens） | 折射高度先扣 padding；含色散 |
| `b/effects/RenderEffect.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs)（Effect） | 追加平台效果与着色器效果 |
| `b/internal/RenderEffect.kt` + `ba/internal/RenderEffect.kt` | [BackdropEffectScope.cs](BackdropEffectScope.cs)（内联） | 落到 RenderEffect 工厂 |
| `b/RuntimeShader.kt` + `ba/RuntimeShader.kt` | [BackdropRuntimeShader.cs](BackdropRuntimeShader.cs) | 包装 RuntimeShader；uniform 重载 |
| `b/RuntimeShaderCache.kt` | [BackdropRuntimeShader.cs](BackdropRuntimeShader.cs)（Cache） | 按 key 复用；clear 只丢引用 |
| `b/internal/InverseLayerScope.kt` | [BackdropLayerTransform.cs](BackdropLayerTransform.cs) | 旋转/缩放求逆；左上原点，不平移 |
| `b/internal/Shaders.kt` | [BackdropShaders.cs](BackdropShaders.cs) | SDF、折射、色散与高光 AGSL 逐字搬运 |
| `b/internal/ShapeProvider.kt` | [BackdropShapeOutline.cs](BackdropShapeOutline.cs) | 按形状/尺寸/密度缓存 Path 与四角 |
| `b/internal/Outline.kt` | [BackdropShapeOutlineProvider.cs](BackdropShapeOutlineProvider.cs) | 矩形/圆角/路径；API 30 分界 |
| `b/internal/Paint.kt` + `ba/internal/Paint.kt` | [BackdropPaint.cs](BackdropPaint.cs) | 模糊、着色器与 Porter-Duff；Plus=Add |
| `b/internal/LayerRecorder.kt` | [BackdropEffectLayer.cs](BackdropEffectLayer.cs) | 按消费者尺寸 + 2×padding 录制 |
| `b/highlight/Highlight.kt` | [BackdropHighlight.cs](BackdropHighlight.cs) | 线宽/模糊/不透明度与三个预置 |
| `b/highlight/HighlightStyle.kt` | [BackdropHighlightStyle.cs](BackdropHighlightStyle.cs) | 三种样式的颜色与 uniform |
| `b/highlight/HighlightModifier.kt` | [BackdropHighlightRenderer.cs](BackdropHighlightRenderer.cs) | 内描边；saveLayer 承载 alpha |
| `b/shadow/Shadow.kt` | [BackdropShadow.cs](BackdropShadow.cs) | 半径 24dp、下移半径/6、黑 10% |
| `b/shadow/ShadowModifier.kt` | [BackdropShadowRenderer.cs](BackdropShadowRenderer.cs) | 离屏外扩后挖空本体 |
| `b/DrawBackdropModifier.kt` | [BackdropDrawer.cs](BackdropDrawer.cs) | 按效果链画背景；裁剪与表面色归接入层 |
| `a/utils/InteractiveHighlight.kt` | [BackdropInteractiveHighlight.cs](BackdropInteractiveHighlight.cs) | 按压进度/位置；整面 8% + 径向 15% |
| `a/utils/InteractiveHighlight.kt`（弹簧） | [BackdropSpring.cs](BackdropSpring.cs) | 闭式解阻尼弹簧；默认阻尼 0.5、刚度 300 |
| `a/utils/DragGestureInspector.kt` | [BackdropPressTracker.cs](BackdropPressTracker.cs) | Down/换手/Up/Cancel 落到 MotionEvent |
| `a/components/LiquidButton.kt` | [BackdropInteractiveTransform.cs](BackdropInteractiveTransform.cs) | 缩放、拉伸与橡皮筋形变公式 |
| `s/RoundedRectangularShape.kt` 等 | [BackdropShape.cs](BackdropShape.cs) | 胶囊/圆角矩形/插值；dp 半径 |
| `s/RoundedRectangleOutline.kt` 等 | [BackdropShapeGeometry.cs](BackdropShapeGeometry.cs) | 矩形、圆弧、G2 三分支 |
| `s/Lerp.kt` | [BackdropShape.cs](BackdropShape.cs)（Lerp） | 0/1 返回原对象；逐角插值夹取 |

未移植：`CanvasBackdrop.kt`、`backdrops/Backdrop.kt`（`onDraw` 包装）、`shadow/InnerShadow*`、
`DrawBackdropModifier` 的 `onDrawBehind/Surface/Front` 与 `exportedBackdrop`，以及示例的
`LiquidToggle` / `LiquidSlider` / `LiquidBottomTabs` / `DampedDragAnimation` / 自适应亮度 / SDF 工具。
当前按钮与弹窗配方不依赖这些能力，内阴影默认值为空。

## AGSL 着色器与形状

着色器源码在 [BackdropShaders.cs](BackdropShaders.cs) 内逐字保留；径向高光按 Android Paint 的预乘 alpha 输出，
`Paint` 不透明度恒为 1，强度只由颜色 uniform 控制。模糊、饱和度与色彩/不透明度走平台 `RenderEffect` 与
`ColorMatrixColorFilter`，无 AGSL。全部着色器需 API 33，以下静默跳过，
高光退回纯色描边（与上游 `setRuntimeShader(null)` 一致）。

| 常量 | 用途 |
|---|---|
| `RoundedRectSdf` | 圆角矩形有向距离场与梯度，供下列着色器拼接 |
| `RoundedRectRefraction` | 透镜折射；uniform `content`/`size`/`offset`/`cornerRadii` 等 |
| `RoundedRectRefractionWithDispersion` | 带色散折射，另有 `chromaticAberration` |
| `DefaultHighlight` | 默认高光；uniform `size`/`cornerRadii`/`color`/`angle`/`falloff` |
| `AmbientHighlight` | 环境高光，只取朝向光源一侧 |
| `InteractiveHighlight` | 按压跟手径向白 15%；uniform `size`/`color`/`radius`/`position` |

形状（Shapes 1.2.1）：

- [BackdropShape.cs](BackdropShape.cs)：`BackdropCapsule` 半径恒为短边一半；`BackdropRoundedRectangle` 的 dp 半径夹在 `[0, minDimension/2]`；
  默认 G2 `Continuous`，`Circular` 走普通圆弧；`Lerp` 逐角插值并夹取，比例为 0/1 返回原对象。
- [BackdropShapeGeometry.cs](BackdropShapeGeometry.cs)：零半径为矩形；`Circular` 或四角顶满的正方形输出圆角矩形；其余用 G2 三次贝塞尔，常量与公式逐项照搬。
- [BackdropShapeOutline.cs](BackdropShapeOutline.cs) 按形状/尺寸/密度缓存 `Path` 与四角半径，供裁切、描边、折射与阴影共用。
- [BackdropShapeOutlineProvider.cs](BackdropShapeOutlineProvider.cs)：矩形 `SetRect`，相同圆角 `SetRoundRect`，其余 `SetPath`（30+）或 `SetConvexPath`（24–29）。

## API 分级

| 分级 | API | 取样与效果 |
|---|---|---|
| `BackdropTier.ColorLayer` | 24–30 | 不取样、无效果；调用方画正式色层 |
| `BackdropTier.Blur` | 31–32 | `RenderNode` 取样；模糊 + 饱和度 + 表面色 |
| `BackdropTier.Full` | 33+ | 另有运行时着色器：折射、色散与着色器高光 |

`BackdropCapabilities.IsLayerRecordingSupported`（API 29）只如实上报平台能力；低于 31 时效果链方法全部静默跳过
（同上游 `if (!isRenderEffectSupported()) return`），配方代码可跨版本共用。

## 升级流程

1. 取上游新提交的 `backdrop/` 与 `shapes/` 子树（`git log --oneline <旧 sha>..<新 sha> -- backdrop`），只对照上表「本模块」列。
2. 同步效果链顺序、`padding` 提升条件、色彩矩阵常量、透镜 uniform 与 AGSL 源码；交互高光保留预乘 alpha 适配。
3. 形状公式与常量按 Shapes 标签逐项对照；输出仍是 `android.graphics.Path` 与 `ViewOutlineProvider`，不引入 Compose 类型。
4. 弹簧参数、起手/跟手/换手语义与 `layerBlock` 形变公式按示例同步，产品差异留在接入层。
5. 更新本文件的上游提交、版本与映射表；真机跑 API 31/32 与 33+ 分级回归，核对 `BackdropCapabilities.Describe()`。
6. 上游许可变更时同步 `LICENSE` 与 `NOTICE`。

## 许可与打包

`LICENSE`（Apache-2.0 全文，与上游逐字节相同）与 `NOTICE`（归属、锁定版本、逐文件来源）随模块入库，必须随 APK 分发。
库工程的 `AndroidAsset` 不保证被头工程继承，头工程需显式打包：

```xml
<ItemGroup>
  <AndroidAsset Include="..\PhotoViewer.Android.Backdrop\LICENSE" Link="Assets\Licenses\AndroidLiquidGlass-LICENSE.txt" />
  <AndroidAsset Include="..\PhotoViewer.Android.Backdrop\NOTICE" Link="Assets\Licenses\AndroidLiquidGlass-NOTICE.txt" />
</ItemGroup>
```

`Tools/check-android-package.py` 需把两项加入 APK 扫描清单；同一份 Apache-2.0 文本覆盖 Backdrop 与 Shapes。

## 硬约束与边界

1. **每消费者一份 scope**：每个取样控件各持 `BackdropEffectScope` 与快照；共用会让同一效果节点在同帧被后画者改写，先画者读到后者内容。
2. **取样顺序**：玻璃元素必须在它所取样的 `LayerBackdropLayout` 子树之外、且在层之后绘制；层外取样订阅 `DescendantInvalidated` 或显式同时失效源与消费者。
3. **硬件画布**：`Canvas.drawRenderNode` 只支持硬件画布，离屏 `View.draw` 与 `Bitmap` 回读不录制；取样前先把画布裁到自身边界或形状。
4. **`TileMode`**：Java 枚举在绑定里是类而非常量，统一用本库 `BackdropTileMode` 四值映射平台实例。
5. **逆变换范围**：只补玻璃元素自身的缩放与旋转（左上原点），不补平移；祖先容器的缩放/旋转不在补偿内。
6. **生命周期**：`Dispose` 后快照与 scope 不可再用；效果层按录制代际自行重录，不逐帧重建 `RenderEffect`。

边界：本库不含令牌、几何、命中区、读屏、悬停、产品弹簧参数与弹窗入窗行为，这些全部留在接入层；
`SurfaceView` 在系统合成器的独立图层上，录不到，`TextureView` 子视图随 `RenderNode` 录制可用；
嵌套层各有录制与合成成本，性能结论只在真机测。硬约束的完整说明与两套绘制骨架见 [usage.md](usage.md)。
