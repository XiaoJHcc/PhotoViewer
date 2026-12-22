# pvrawdevelop

`pvrawdevelop` 是 PhotoViewer 面向 `rawmakase-core` 的窄 C ABI 封装，产出 C 动态库（`cdylib`）与静态库（`staticlib`）。接口只暴露不透明句柄、参数与设置结构、状态码和拥有所有权的像素帧，不使用 Base64、serde 或 UI 依赖。

## 构建与测试

本 crate 自带 `[workspace]`，独立于上游 workspace，并使用自己的 `Cargo.lock` 和 target 目录。

```sh
cd PhotoViewer.RawDevelop.Native/pvrawdevelop

cargo build --release
# 测试（与并行开发隔离 target 锁时）
CARGO_TARGET_DIR="$PWD/target" cargo test
CARGO_TARGET_DIR="$PWD/target" cargo test --features test-panic
CARGO_TARGET_DIR="$PWD/target" cargo check --no-default-features
cargo fmt --check
```

- 产物位置（默认）：`target/release/libpvrawdevelop.dylib`、`target/release/libpvrawdevelop.a`（macOS），Windows 为 `target/release/pvrawdevelop.dll`、`target/release/pvrawdevelop.lib`。
- 头文件：`include/pvrawdevelop.h`。C# 使用 `DllImport("pvrawdevelop", CallingConvention = CallingConvention.Cdecl)` 或 NativeAOT 直接 P/Invoke；`pv_frame` 与 `pv_export_options` 均按 `StructLayout.Sequential` 布局。
- `[profile.dev]`、`[profile.test]` 中本 crate 与全部依赖均为 `opt-level = 1`，`[profile.release]` 中本 crate 为 `opt-level = 3`、依赖 `opt-level = 1`；`dev`/`release` 固定 `panic = "unwind"`（test harness 本身也使用 unwind），保证 `catch_unwind` 有效且后台线程栈占用可控。
- feature：`default = []`。`edit`/`export` 是本 crate 必需能力，直接写死在 `rawmakase-core` 依赖的 `features`（基础与 macOS/Windows `target` 依赖一致合并）中而非本 crate 的可选 feature，因此 `--no-default-features` 可正常编译；macOS target 依赖额外启用 `gpu-metal`、Windows 额外启用 `gpu-dx12`。唯一可选 feature `test-panic` 额外编译 `pv_test_panic`（正式交付构建不应开启；C 侧需定义 `PVRAWDEVELOP_ENABLE_TEST_PANIC` 才会看到头文件声明）。
- `pv_renderer_render_output` 直接调用 core 的 `Renderer::render_output`，通过 `into_samples16()` 零拷贝移交 `Vec<u16>`，不经过 8-bit 帧、HDR roll-off 或 Base64。

## 状态码、错误类别与最后错误

所有返回 `pv_status` 的函数返回 `0`（`PV_STATUS_OK`）或错误码，并保证：

1. **绝不 unwind 出 C 边界**：每个 `extern "C"` 入口的函数体都经统一的 `ffi_status` 或 `ffi_value` 包裹 `std::panic::catch_unwind`。捕获 panic 时返回 `PV_STATUS_PANIC`，错误类别为 `PV_ERROR_KIND_PANIC`，错误消息包含 panic 内容。Rust 默认 panic hook 仍会向进程 stderr 打一行 panic 记录，但栈展开被拦截在边界内，进程不会终止或崩溃。
2. **参数与句柄拒绝**：null 的必填出参/字符串返回 `PV_STATUS_INVALID_ARGUMENT`；null、已销毁、伪造或类型不匹配的句柄返回 `PV_STATUS_INVALID_HANDLE`（包括把 `NULL` 传给 `pv_*_destroy`）。句柄值只作注册表键，从不直接解引用；错误类型不匹配时不会销毁原句柄。
3. **core 错误映射**：`rawmakase-core::ErrorKind` 映射为 `Cancelled → PV_STATUS_CANCELLED`、`Invalid → PV_STATUS_INVALID`、`Unsupported → PV_STATUS_UNSUPPORTED`、`Missing → PV_STATUS_MISSING`、`Changed → PV_STATUS_CHANGED`、`Exists → PV_STATUS_EXISTS`、`NotOpen → PV_STATUS_NOT_OPEN`、其余为 `PV_STATUS_ERROR`；更细的 `Missing` 子类别（File/Profile/Raster/Model）由 `pv_last_error_kind()` 提供。
4. **线程局部 last error**：`pv_last_error_status()`、`pv_last_error_kind()`、`pv_last_error_message()`、`pv_last_error_message_len()` 查询调用线程最近一次失败信息。任何返回 `pv_status` 的调用在成功时会清空该线程 last error，因此 `pv_last_error_message()` 返回的 UTF-8 指针在下一次同线程状态调用前有效；C# 应立即复制为托管字符串。`pv_status_name` 返回静态只读字符串，不受线程状态影响。

## 线程与同步模型

- `pv_context_create`、open、decode、render、export 全部是**同步阻塞**调用；open/decode/render/export 等耗时调用必须由 C# 放到后台 worker 线程执行，禁止在 UI 线程直接调用。
- `Context`、`Photo`、`Image` 内部可跨线程共享，但每个 `pv_photo_*` 句柄只持有自己的一个 `EditSession`（`Mutex` 保护），参数 `set` 一律使用 `Gesture::Released`，每次成功修改对应一个 History 步骤。Recipe 快照在 render/export 开始时一次性复制并立即释放 session 锁，因此导出期间后续编辑不会改变正在导出的参数。
- **`Renderer` 非线程并发**：一个 `pv_renderer` 必须由调用方在同一线程/同一串行队列上串行调用和销毁（内部 `Mutex` 仅作兜底）。不要让两个线程并发调用同一个 Renderer 的 render 与 destroy。
- `Cancel` 内部是 `Arc<AtomicBool>`。`pv_cancel_request` 幂等、可重复调用、线程安全；传入长操作的 `pv_cancel` 指针也可传 `NULL` 表示不取消。调用方可在请求取消后于另一线程直接 `pv_cancel_destroy`：已在途操作持有自己的 `Arc<AtomicBool>` 引用，仍能读到取消标志，句柄销毁后再次用该指针调用会被注册表拒绝为 `PV_STATUS_INVALID_HANDLE`。`pv_cancel_reset(cancel)` 将标志清回 `false`，供下一项任务复用同一个 Cancel 句柄；应在上一任务已结束（或确实希望仍在运行的任务继续执行）后再 reset。
- `pv_photo_uses_ai_denoise(photo, out_value)` 返回当前 session recipe 的 `Recipe::uses_ai_denoise()`（开关启用且 Amount > 0，即实际会执行 AI Denoise 的状态）的 `0`/`1` 值，用于区分默认 Amount 为 0.5 但开关 `enabled = false` 的情况（此时返回 `0`）。
- `Photo` 打开时即通过 `photo.adobe_default()` 建立初始 `EditSession`；`pv_photo_get_parameter` / `pv_photo_set_parameter` 使用 `Parameter::named`（如 `"exposure"`、`"temperature"`，传入 recipe 单位，如 RAW 色温为 kelvin）。滑块拖动使用 `pv_photo_set_parameter_gesture(photo, name, value, gesture)`：`gesture = 0`（`PV_GESTURE_HELD`）的连续修改合并为一个 History 步骤，`gesture = 1`（`PV_GESTURE_RELEASED`）结束当前手势步骤；松手时可调用 `pv_photo_release_gesture(photo)` 结束仍保持的手势（不附带新值变更）。一旦手势释放（显式 `release_gesture` 或一次 `Released` 编辑），下一次编辑开始新的 History 步骤。原有 `pv_photo_set_parameter` 等价于 `gesture = 1`。
- `pv_image_stats(image, out_width, out_height)` 返回 `Image::stats()` 的解码宽高（两个出参都必须非空）。注意 core `DecodeStats` 的宽高是**方向旋转与裁剪之前**的解码像素尺寸；渲染视图实际尺寸以 `pv_frame` 的 `width`/`height` 为准。

## 像素帧布局与释放

所有返回像素均为直接内存指针（零 Base64），由 Rust `Vec` 拥有：

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `data` | `void*` | 样本起始地址，行从上到下，像素内交错，无行对齐填充 |
| `width` / `height` | `uint32_t` | 像素宽高 |
| `channels` | `uint32_t` | 每像素样本数（普通 render 为 3，RGB） |
| `sample_format` | `uint32_t` | `PV_SAMPLE_U8 = 0`、`PV_SAMPLE_U16 = 1`、`PV_SAMPLE_F16_BITS = 2`（IEEE 半精度位模式存于 `u16`） |
| `len` | `uint64_t` | 样本元素个数 = `width * height * channels` |
| `capacity` | `uint64_t` | 底层分配容量（元素个数），供 `Vec::from_raw_parts` 原样重建 |
| `flags` | `uint32_t` | 标志位：`PV_FRAME_FLAG_ON_GPU = 1`（未设置即 0 表示 CPU 渲染/回退） |

- 字节长度：`len * 2`（16-bit 格式）或 `len`（u8）。
- 64 位平台 `sizeof(pv_frame) == 48`，字段偏移依次为 `data=0`、`width=8`、`height=12`、`channels=16`、`sample_format=20`、`len=24`、`capacity=32`、`flags=40`（末尾 44–47 为 8 字节对齐的尾部填充，由编译器自动处理）。C# 使用 `[StructLayout(LayoutKind.Sequential)]`（8 字节指针对齐）声明相同字段顺序即可，无需手动填充字段。
- `flags` 的 GPU 标记直接取自 core：普通 `pv_renderer_render` 用 `Frame::on_gpu()`（GPU 全部或部分参与渲染即为 1，此时像素由 GPU 完成后读回扩宽）；`pv_renderer_render_output` 用 `RenderedOutput::on_gpu()`（GPU 执行 develop pass 或早期阶段即为 1，CPU finishing 与格式转换不影响该位）。当 `flags & PV_FRAME_FLAG_ON_GPU == 0` 时调用方即可判定该帧为纯 CPU 渲染或 CPU 回退结果。
- `pv_renderer_render` 返回 `Frame::rgb16()`：sRGB 编码 16-bit RGB（GPU 完成帧为 8-bit 值扩宽，`sample_format` 为 `PV_SAMPLE_U16`）。
- `pv_renderer_render_output(..., output_spec, ...)` 的 `output_spec` 取值：
  - `0`（`PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT`）：线性 scRGB，`channels = 4`（RGBA，alpha 为 1.0 的 half bits），保留负值和大于 1 的高光，`sample_format = PV_SAMPLE_F16_BITS`。
  - `1`（`PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT`）：Display P3（sRGB 传递曲线），`channels = 4`（RGBA），`sample_format = PV_SAMPLE_F16_BITS`。
  - `2`（`PV_RENDER_OUTPUT_DISPLAY_P3_RGB16`）：Display P3（sRGB 传递曲线，裁剪到 0–1），`channels = 3`（RGB），无符号 16-bit 级别值，`sample_format = PV_SAMPLE_U16`。
  前两种格式中每个 `u16` 元素是 IEEE 半精度浮点位模式（C#/Metal 端按 half 解码），不是普通整数色阶。
- 只有返回 `PV_STATUS_OK` 时 `out_frame` 才持有分配内存（函数入口会先把 `out_frame` 清零）；成功后调用方拥有它，必须且只能调用一次 `pv_frame_free(&frame)` 释放。`pv_frame_free` 按 `sample_format` 用 `(data, len, capacity)` 重建 `Vec<u8>` 或 `Vec<u16>` 并 drop，然后清零结构体；对 NULL、已清零、格式未知、`len > capacity`、尺寸乘法溢出或 16-bit 数据指针未按 `u16` 对齐（地址为奇数）的结构体返回 `PV_STATUS_INVALID_ARGUMENT` 而不释放。
- **同一帧严禁按值复制后重复 `free`**：`pv_frame` 是按值传递所有权的结构体，复制副本仍指向同一块分配，释放任意一份后其他副本的 `data` 立即悬垂。C# 声明 `pv_frame_free` 时必须按引用传入（`ref pv_frame`，例如 `[DllImport("pvrawdevelop", CallingConvention = CallingConvention.Cdecl, EntryPoint = "pv_frame_free")] static extern int FrameFree(ref PvFrame frame);`），不能按值传入；这样 Rust 侧清零的是调用方手中的那份结构体。

## 生命周期与销毁顺序

句柄创建/销毁函数成对提供：`pv_context_create/destroy`、`pv_photo_open/destroy`、`pv_image_decode_full/destroy`、`pv_renderer_create/destroy`、`pv_export_create/destroy`、`pv_cancel_create/destroy` 及 `pv_frame_free`。

销毁顺序由 **C# orchestration** 负责。推荐单张照片会话的释放序列：

1. `pv_cancel_request` 请求取消所有在途任务（如 decode/render/export），并等待这些同步调用在后台 worker 上返回（可返回 `PV_STATUS_CANCELLED`）。
2. `pv_renderer_destroy` 释放 Renderer（尽早释放显存和预览缓存）。
3. `pv_image_destroy` 释放完整解码 Image。
4. 对未释放帧调用 `pv_frame_free` 释放像素缓冲。
5. `pv_export_destroy`（若持有 Export 句柄）、`pv_photo_destroy` 释放会话与照片。
6. `pv_context_destroy` 最后释放 Context；`pv_cancel_destroy` 在最后不再需要取消标志时销毁。

一个句柄销毁后其值永久失效，再传给任何 API 都返回 `PV_STATUS_INVALID_HANDLE`，重复销毁同一指针也只会得到该错误码而不会二次释放内存。`Context` 内部被 `Photo` 克隆引用，因此提前销毁 C# 侧 `Context` 句柄不会使存活的 `Photo` 悬垂，但仍应按上述顺序销毁以控制资源峰值。

## XMP 互通与 UTF-8 文本释放

跨 ABI 返回的 UTF-8 字符串统一使用拥有所有权的 `pv_text` 结构（不使用 Base64）：

- 布局：`data`（`char*`）在偏移 0，`len`（`size_t`）在偏移 8，64 位平台 `sizeof(pv_text) == 16`。`data` 是以 NUL 结尾的 UTF-8 缓冲区，`len` 为不含末尾 NUL 的字节数，C# 可直接按 `len` 复制 UTF-8 字节或用 `Marshal.PtrToStringUTF8` 读取。
- 返回 `pv_text` 的函数入口会先将 `out` 清零（`data = NULL, len = 0`）；只有返回 `PV_STATUS_OK` 才持有内存。调用方获得后必须且只能调用一次 `pv_text_free(&text)` 释放（内部 `CString::from_raw` 重建并 drop，再将结构体清零）。NULL 或已清零/已释放的结构体返回 `PV_STATUS_INVALID_ARGUMENT`。
- **严禁按值复制 `pv_text` 后重复 `free`**。C# 中 `pv_text_free` 的参数必须声明为 `ref`（如 `static extern int TextFree(ref PvText text);`），`out_info` / `out_text` 参数用 `out`（或 `ref`）传入以接收结构体。

接口：

- `pv_photo_apply_xmp(photo, path, text, lenient, out_info)`：把 NUL 结尾 UTF-8 `text` 交给 `Context::photo_settings_from_str` 按 sidecar 规则解析。`path` 只是逻辑 sidecar 路径（`NULL` 时用打开照片自身的路径），**绝不从文件系统读取该路径**（路径不存在也能正常应用文本）。以 `photo.adobe_default()` 为基底应用：`lenient = 0` 走严格 `apply_settings`（无法完整应用则报错返回），`lenient = 1` 走 `apply_settings_lenient` 尽力应用并收集 warnings。成功后用结果 recipe **重置 `EditSession`**（历史清空，刚应用完 `can_undo == 0`）。`out_info` 返回 UTF-8 JSON：`{"skipped":[...],"warnings":[...],"substitute":null}` 或 `"substitute":"<profile>"`。应用时不传预解码 `Image`（core `image = None`），因此需要像素测量的 Auto/无校正 Upright 按 core 规则暂不测量。
- `pv_photo_xmp_packet(photo, out_text)`：取当前 `EditSession` 的 recipe 快照，用 `Photo::xmp_packet` 编码为完整 Camera Raw XMP 包（`crs:*` 属性、曲线与配置；`crs:RawFileName` 为源文件名，源为 JPEG/TIFF 等渲染格式时 `dc:format` 写对应 MIME，RAW 时为空）。返回文本可直接再次传给 `pv_photo_apply_xmp` 做往返恢复。
- `pv_photo_recipe_json(photo, out_text)`：取当前 `EditSession` 的 recipe 快照，返回 `Recipe::to_json()` 的完整编辑 JSON `pv_text`（用 `pv_text_free` 释放）。
- `pv_renderer_render_output_recipe_json(renderer, photo, image, recipe_json, view_kind, a0..a3, output_spec, cancel, out_frame)`：Before/After 或快照预览用。用 `Recipe::from_json` 解析并校验 NUL 结尾 UTF-8 `recipe_json` 后渲染该不可变快照，**完全不读取或修改 `photo` 的 `EditSession` 与 Undo/Redo History**（`photo` 句柄仍须为存活 Photo）。`view_kind`/`a0..a3`、`output_spec`（0/1/2）、`cancel`、`flags`/`PV_FRAME_FLAG_ON_GPU` 与像素格式规则同 `pv_renderer_render_output`。成功返回的 `pv_frame` 用 `pv_frame_free` 释放；失败时 `out_frame` 保持清零。

## 导出设置

`pv_export_create` 接收 `pv_export_options` 和目标路径。它先检查 `out_export` 非空并立即将其写为 `NULL`，再校验 `options`（因此即使 `options` 为 `NULL` 或其他参数校验失败，调用方 `*out_export` 也是干净的 `NULL`，不会残留旧句柄值）：



- `format`：`PV_EXPORT_JPEG = 0` 或 `PV_EXPORT_TIFF = 1`，路径扩展名必须对应为 `.jpg`/`.jpeg` 或 `.tif`/`.tiff`（大小写不敏感）。JPEG 由 core 编码，TIFF 由 core 输出 16-bit TIFF。
- `quality`：`1..=100`（JPEG 编码质量；TIFF 也做 1..=100 范围校验）。
- `long_edge`：长边像素上限，`0` 表示原尺寸（只缩小不放大）。
- `replace`：`0` 不覆盖已有目标（导出返回 `PV_STATUS_EXISTS`），`1` 覆盖目标文件。源照片本身与 RAW 文件永不覆盖。
- `capture` / `develop`：`0` 或 `1`，设置 `Include::Custom` 下的拍摄元数据（EXIF）与调色元数据（Camera Raw XMP）开关；位置元数据不写入。

`pv_export_run(export, photo, image_or_null, cancel, out_width, out_height)` 开始时捕获一次 recipe 快照；`image_or_null` 非空时走 `Photo::export_image` 复用该已解码 `Image`（其归属和是否满足全分辨率特性由 core 校验），为空时走 `Photo::export` 并自动复用 `Photo` 当前仍持有的全分辨率解码。`out_width`、`out_height` 可传 `NULL`。

导出队列捕获执行配方使用 `pv_export_run_recipe_json(export, photo, image_or_null, recipe_json, cancel, out_width, out_height)`：入队时用 `pv_photo_recipe_json` 捕获一次配方字符串（或调用方持有的 `Recipe::to_json` 文本），执行时用 `Recipe::from_json` 解析出不可变快照并按 Export 句柄的 target/settings 导出，**完全不读取或修改 `EditSession` 与 Undo/Redo History**。`image_or_null` 非空走 `Photo::export_image`，为空则把解析出的 recipe 直接传给 `Photo::export`。与 `pv_export_run` 一样为同步阻塞函数，须放在 C# 后台 worker 执行；不同目标并发/排队导出建议各自使用独立的 Export 句柄（一个 Export 句柄绑定固定 target）。
