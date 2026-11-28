# 使用与设计对接指南

> 本指南说明 Backdrop 类库在 Android Views 侧的接入方式：上游 Compose 语义如何落到 `View` 与 `Canvas`，以及栏底材质与玻璃按钮的两套绘制骨架。库的定位、上游锁定与硬约束见 [AGENTS.md](AGENTS.md)。

## 录制与取样

- **录制**：`LayerBackdropLayout.DispatchDraw` 用 `RenderNode.BeginRecording(w, h)` 得到的 `RecordingCanvas` 绘制背景与整棵子树，再把同一个 `RenderNode` 绘制上屏。上屏与取样来自同一份显示列表，不会漏掉只走硬件录制路径的 `TextureView`，也避免每帧两次遍历。软件画布（离屏 `View.draw`、`Bitmap` 回读）不录制：`Canvas.drawRenderNode` 只支持硬件画布。
- **多层**：`CombinedBackdrop` 按数组顺序调用各源，各源共用同一份 `BackdropDrawContext`；它不持有节点。带效果链时，消费者的效果层把组合结果整体录进自己的本地节点，效果作用在合成结果上，避免逐源模糊后叠加。嵌套的 `LayerBackdropLayout` 仍各有自己的源层录制。
- **取样**：`LayerBackdrop.DrawBackdrop` 先按 `context.LayerTransform` 追加逆变换，再按
  `translate(层窗口原点 − 画布窗口原点)` 画节点，等价上游 `withTransform { inverseTransform; translate(-localPositionOf) }`。
  `BackdropDrawContext.ForView` 从视图自身读 `ScaleX` / `ScaleY` / `Rotation`，也提供
  `ForView(view, buffer, layerTransform)` 与 `WithLayerTransform` 供画布矩阵变换使用。逆变换原点固定在左上角，
  平移不参与逆变换，视图在窗口中的位置已含平移，取样原点差把它抵消；滚动容器偏移同样由 `GetLocationInWindow` 反映。**取样会把整层画出来**，调用方必须先在画布上裁到自己的边界或形状，否则取样内容会溢出。
- **取样顺序**：玻璃元素不得位于它所取样的 `LayerBackdropLayout` 子树内；取样方在层之后绘制时本来就读到本帧内容，硬件渲染下可订阅源容器的 `DescendantInvalidated`，让层之外的取样视图在同次遍历前标脏。已知源内容将变化时（如 EGL 提交照片帧），可显式同时失效源和消费者。
- **RuntimeShader**：`BackdropRuntimeShaderCache` 按 key 复用着色器。uniform 是着色器对象上的状态，同一帧内多个组件不能共用一份缓存，否则后设的 uniform 会覆盖先前的绘制；每个绘制器/组件各持一份。AGSL 需 API 33，着色器对象可同时作为 `Paint.SetShader` 与 `RenderEffect` 输入。

## 效果层与生命周期

- **效果层归属**：`BackdropEffectScope` 每个绘制消费者一份，内部持有一张可复用效果层；`Build()` 的快照携带该所有者。`BackdropEffectLayer` 只按本次消费者建节点：宽 `ceil(context.WidthPx + 2 × padding)`，高同理（padding 为浮点），与源层大小无关。录制时先 `translate(padding)`，裁切形状在消费者坐标，再把源层按「源层窗口原点 − 消费者画布原点」画进去；元素缩放/旋转只在录制背景取样时求逆，上屏只做 `translate(-padding)` 并继续跟随元素自身的画布变换。于是 Lens 的 `size`（消费者尺寸）与节点内本地坐标一致，控件不在源层原点也不影响。节点复用，不逐帧新建；手动 `new BackdropEffect(...)` 会新建一份效果层，逐帧绘制应使用 `BackdropEffectScope.Build()`。
- **效果重录**：`LayerBackdrop` 在每次源层录制和 `Invalidate()` 时递增内容代际；`CombinedBackdrop` 汇总子源代际。消费者效果层只在源代际、消费者原点/尺寸、层变换、padding、效果引用变化时重录显示列表，重录后重设一次 `RenderEffect`；带裁切形状时每次都重录（`Path` 可变）。效果节点创建时 `SetUseCompositingLayer(true)`，不依赖当前是否存在可见消费者。调用方按密度与尺寸缓存配方快照（见下文用法骨架），本库不逐帧重建 `RenderEffect`。`Build(paddingOverridePx)` 可让矩形消费者以自身边界作为 Clamp 边缘；按钮等需要配方外扩的组件仍使用默认 `Build()`。
- **每消费者一份 scope**：同一源层上的不同位置/尺寸控件必须各自持有 `BackdropEffectScope`。共用一份 scope（例如六处栏底共用一个材质对象）会让同一张效果节点在同一帧内被后画的消费者改写，先画的消费者在渲染时读到后者的内容。公共 API 无法从 `BackdropDrawContext` 可靠地猜出消费者身份，归属由调用方按控件建立。
- **生命周期**：`BackdropEffectScope.Dispose()` 丢弃它持有的效果节点与着色器缓存，之后快照与 scope 都不可再用；`BackdropEffectScope.Reset()` 只重置效果链，不释放节点。`CombinedBackdrop` 不持有资源，不需要 `Dispose`。`LayerBackdropLayout` 释放自己的源层节点。高光/阴影绘制器各自 `Dispose`。
- **`TileMode`**：Java 枚举在绑定里是类而非常量，故本模块自带 `BackdropTileMode` 四值并映射到平台实例。

## 绘制顺序

- **形状与裁切**：`BackdropDrawer.Draw(..., Path clipPath)` 的路径用玻璃元素坐标，录制时先加 `padding` 再 `ClipPath`，即内容先被裁切再上效果；高光裁在 `BackdropShapeOutline.Path` 内，阴影按同一轮廓在形状外生成。接入层逐帧复用同一个 `BackdropShapeOutline`，避免重复构造 G2 路径。
- **高光**：`BackdropHighlightRenderer.Draw` 在形状内描边，`Canvas.saveLayer` 承载整体 alpha 与混合模式；线宽、模糊、角度、衰减与上游同名参数对应。`Plain` 无着色器，`Default` / `Ambient` 在 API 33+ 用 AGSL，33 以下退回纯色。
- **阴影**：`BackdropShadowRenderer.Draw` 在离屏层内先画模糊形状、再用清除模式挖掉本体，最后把层画在形状外；投影可以超出视图边界时由宿主提供不裁切的绘制范围。

## 按压交互

- `BackdropPressTracker` 不检查触控容差，Down 即起手，Move 跟手，PointerUp 换手，Up/Cancel 收尾；它应挂在承担布局/触摸/读屏的锚点视图上，玻璃材质视图的视觉变换不影响触点局部坐标（上游指针坐标同样不受 `graphicsLayer` 影响）。
- `BackdropInteractiveHighlight` 用闭式解弹簧推进按压进度与位移，颜色、径向半径与弹簧参数缺省取上游默认、可由调用方按令牌覆盖；`DrawRadial` 只画跟手径向高光，供悬停等接入层差异。
- `BackdropInteractiveTransform` 按上游 `layerBlock` 公式给出缩放、拉伸与橡皮筋位移。帧由接入层驱动，本库不持有视图或计时器。

## 用法骨架

### 栏底材质

```csharp
// 场景层：照片 + 栏位（不含玻璃控件）
var scene = new LayerBackdropLayout(context);
root.AddView(scene);
// …往 scene 里放主图与栏内容

// 栏底材质：每个取样视图各持一份 scope 与快照（不要跨控件共用）。
private readonly BackdropEffectScope _effects = new();
private readonly int[] _location = new int[2];
private BackdropEffect _effect = BackdropEffect.None;
private (float Density, int Width, int Height) _effectKey = (-1f, 0, 0);

// 只在配方参数、密度或取样尺寸变化时重建。
private void RefreshEffect(BackdropDrawContext context)
{
    var key = (context.Density, (int)context.WidthPx, (int)context.HeightPx);
    if (key == _effectKey) return;

    _effectKey = key;
    _effects.Apply(scope =>
    {
        scope.Vibrancy();
        scope.Blur(scope.DpToPx(8f));
    }, context.Density, context.WidthPx, context.HeightPx);
    _effect = _effects.Build();
}

protected override void OnDraw(Canvas canvas)
{
    if (BackdropCapabilities.Tier == BackdropTier.ColorLayer)
    {
        canvas.DrawColor(TokenColor);        // 正式色层外观
        return;
    }

    var context = BackdropDrawContext.ForView(this, _location);
    RefreshEffect(context);

    int save = canvas.Save();
    try
    {
        canvas.ClipRect(0, 0, Width, Height);
        BackdropDrawer.Draw(canvas, _scene.Backdrop, _effect, context);
    }
    finally
    {
        canvas.RestoreToCount(save);
    }

    canvas.DrawColor(TokenColor);            // 表面色层
}

// 视图销毁时：_effects.Dispose();
```

六处栏底与带衬底 EXIF 若共用一个材质对象，必须把 `BackdropEffectScope` 与快照拆到每个取样视图；离屏占用按每个消费者节点（各自尺寸 + 2 × padding）之和估算，不按源层整幅尺寸计。

### 玻璃按钮

玻璃按钮（上游 `LiquidButton` 配方）在形状、效果、阴影与高光上的接法：

```csharp
var density = Resources?.DisplayMetrics?.Density ?? 1f;
var shape = new BackdropCapsule();
var outline = new BackdropShapeOutline(shape);
var effects = new BackdropEffectScope { Shape = shape }; // 每个控件一份
var shadow = new BackdropShadowRenderer();
var highlight = new BackdropHighlightRenderer();

// 尺寸/密度变化后、每帧绘制前：
outline.Update(Width, Height, density);
effects.Apply(scope =>
{
    scope.Vibrancy();
    scope.Blur(scope.DpToPx(2f));
    scope.Lens(scope.DpToPx(12f), scope.DpToPx(24f));
}, density, Width, Height);
var effect = effects.Build();
var context = BackdropDrawContext.ForView(this, _location);

shadow.Draw(canvas, outline, BackdropShadow.Default);   // 内容之前
int save = canvas.Save();
canvas.ClipPath(outline.Path);
BackdropDrawer.Draw(canvas, scene.Backdrop, effect, context);
canvas.DrawColor(surfaceColor);                         // 令牌表面色在接入层
canvas.RestoreToCount(save);
highlight.Draw(canvas, outline, BackdropHighlight.Default); // 内容之后

// 视图销毁时：effects.Dispose(); shadow.Dispose(); highlight.Dispose();
```
