namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// RAW 调色原生引擎窄端口（B1）。接口只接受本机文件系统路径与纯托管数据；
/// <c>IFileRef</c> 解析与非本地介质物化及租约归 B2 会话层，不进入本端口。
/// </summary>
/// <remarks>
/// <para>底层 API 全部为同步阻塞调用（打开、全尺寸解码、渲染、导出均可能耗时），调用方必须放到后台 worker 线程执行，严禁在 UI 线程直接调用。</para>
/// <para>实现方不内置调度器，也不把任务切换到 UI 线程。</para>
/// </remarks>
public interface IRawDevelopEngine
{
    /// <summary>
    /// 打开本地 RAW 并同步完成全尺寸解码与初始 Renderer 创建，返回独立会话句柄。
    /// Open 开始时先对原生 cancel 执行 <c>pv_cancel_reset</c>；取消令牌在打开/解码期间触发原生 <c>pv_cancel_request</c>，取消导致打开失败时抛 <see cref="RawDevelopEngineException"/>（Status = <c>PV_STATUS_CANCELLED</c>）。
    /// </summary>
    /// <param name="engineLocalPath">原生引擎可直接读取的本机路径；非本地路径须先由 B2 物化。</param>
    /// <param name="dataDirectory">外部 camera-profiles / lens-profiles / xmp-presets 所在目录，null 或空字符串表示不配置。</param>
    /// <param name="useGpu">true 使用默认 GPU（不可用时由 core 回退），false 强制关闭 GPU。</param>
    /// <param name="cancellationToken">仅作用于本次打开与解码的取消令牌；会话建立后调用方改走 <see cref="IRawDevelopEnginePhoto.CancelOutstanding"/> 或在释放前停止 worker。</param>
    IRawDevelopEnginePhoto OpenPhoto(
        string engineLocalPath,
        string? dataDirectory,
        bool useGpu,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 单张 RAW 的原生编辑/渲染会话。方法均不抛跨边界 panic，而是以 <see cref="RawDevelopEngineException"/> 报告原生失败。
/// </summary>
/// <remarks>
/// <para><b>线程约定</b>：同一 <see cref="IRawDevelopEnginePhoto"/> 实例除 <see cref="CancelOutstanding"/> 外的全部方法（含 <see cref="Dispose"/>）必须由调用方串行化到同一个后台 worker 线程或同一串行队列上调用，不得并发调用；<see cref="CancelOutstanding"/> 是唯一允许从其它线程并发调用的方法。</para>
/// <para><b>取消与显式 reset 语义</b>：各工作方法自身绝不自动执行 <c>pv_cancel_reset</c>，避免抹掉已注册的 <see cref="CancelOutstanding"/>。由 B2 在 <c>RunOnEngineAsync</c> 持有引擎串行闸（<c>_engineGate</c>）后按顺序执行：先 <see cref="ResetCancellation"/>，再检查取消令牌，最后注册令牌回调到 <see cref="CancelOutstanding"/> 并开始工作。这样注册完成后到达的取消请求不会被后续任何工作方法清除。</para>
/// <para><b>释放</b>：<see cref="Dispose"/> 自身不阻塞等待在途 worker 调用返回：它先发起非阻塞的取消请求，随后按 renderer → image → photo → context → cancel 顺序销毁句柄。为避免 worker 仍在访问句柄时被销毁，B2 必须先停止 worker（或先取消并等待 worker 退出），再调用 <see cref="Dispose"/>。</para>
/// </remarks>
public interface IRawDevelopEnginePhoto : IDisposable
{
    /// <summary>
    /// 请求取消在途或即将开始的长任务。线程安全，可在任意其它线程并发调用；
    /// 只执行一次非阻塞 <c>pv_cancel_request</c>，不执行 <c>pv_cancel_reset</c>，也不修改会话参数。
    /// 在 <see cref="ResetCancellation"/> 被显式调用前，原生取消标志一直保持，后续工作调用若传 native cancel 也会观察到该取消。
    /// </summary>
    void CancelOutstanding();

    /// <summary>
    /// 显式清除原生取消标志（<c>pv_cancel_reset</c>），使会话可开始下一项可取消工作。
    /// 必须在引擎串行闸内、上一项可取消任务已经结束（或明确要让在途任务继续运行）后由 worker 调用；
    /// 推荐顺序：<c>ResetCancellation</c> → 检查取消令牌 → 注册令牌回调到 <see cref="CancelOutstanding"/>。
    /// </summary>
    void ResetCancellation();

    /// <summary>
    /// 当前会话 recipe 是否实际启用 AI Denoise（开关打开且 Amount &gt; 0）。用于区分默认 Amount 为 0.5 但开关关闭（false）的状态。
    /// </summary>
    bool UsesAiDenoise { get; }

    /// <summary>
    /// 将完整 XMP 包文本以 sidecar 规则应用到 <c>adobe_default</c> 基底，并重置会话历史（应用后 <see cref="CanUndo"/> 为 false）。
    /// </summary>
    /// <param name="packet">完整 XMP XML 文本（不从路径读取）。</param>
    /// <param name="lenient">true 尽力应用并收集 skipped/warnings；false 严格应用、无法完整应用即抛异常。</param>
    RawDevelopApplyResult ApplyXmp(string packet, bool lenient);

    /// <summary>读取当前配方的 XMP 字节包与原生 <c>Recipe::to_json</c> 文本，解析标量编辑；基线用 <c>TryReadBaseline</c> 尽力提取，缺失时为 null。</summary>
    RawDevelopRecipeSnapshot GetRecipeSnapshot();

    float GetParameter(string name);

    /// <summary>
    /// 设置参数。<paramref name="held"/> 为 true 时进入 Held 手势（连续修改合并为一个 History 步骤），
    /// false 时作为 Released 编辑立即结束当前手势步骤。
    /// </summary>
    void SetParameter(string name, float value, bool held);

    /// <summary>结束仍处于 Held 的手势而不附带新值变更。</summary>
    void ReleaseGesture();

    /// <summary>撤销最近一个 History 步骤，返回是否实际移动。</summary>
    bool Undo();

    /// <summary>重做最近撤销的步骤，返回是否实际移动。</summary>
    bool Redo();

    bool CanUndo { get; }

    bool CanRedo { get; }

    /// <summary>按当前会话配方快照、视图与输出规格渲染；若此前调用过 <see cref="DropRenderer"/>，本次调用惰性重建 Renderer。</summary>
    RawDevelopFrame Render(RawDevelopView view, RawDevelopRenderOutputSpec spec);

    /// <summary>
    /// 渲染 <paramref name="snapshot"/> 中固定的原生配方快照（Before/After 或历史快照预览），
    /// 完全不读取也不修改当前会话的配方、参数或 Undo/Redo History。与 <see cref="Render"/> 共用 Renderer 惰性重建规则。
    /// </summary>
    RawDevelopFrame RenderSnapshot(RawDevelopRecipeSnapshot snapshot, RawDevelopView view, RawDevelopRenderOutputSpec spec);

    /// <summary>以当前会话的配方快照导出到本机目标路径；每次导出独立创建、运行并销毁原生 Export 句柄。</summary>
    RawDevelopExportResult Export(string target, RawDevelopExportOptions options);

    /// <summary>
    /// 以 <paramref name="snapshot"/> 中固定的原生配方 JSON 快照导出到本机目标路径，
    /// 完全不读取或修改当前会话的 <c>EditSession</c> 与 Undo/Redo History。每次导出独立创建、运行并销毁原生 Export 句柄。
    /// </summary>
    RawDevelopExportResult ExportSnapshot(RawDevelopRecipeSnapshot snapshot, string target, RawDevelopExportOptions options);

    /// <summary>已解码全尺寸 Image 的统计宽度（方向旋转与裁剪之前，非渲染输出尺寸）。</summary>
    uint ImageWidth { get; }

    /// <summary>已解码全尺寸 Image 的统计高度（方向旋转与裁剪之前，非渲染输出尺寸）。</summary>
    uint ImageHeight { get; }

    /// <summary>销毁并置零内部 Renderer 句柄以尽早回收显存；重复调用安全，下一次 <see cref="Render"/> 惰性重建。</summary>
    void DropRenderer();
}
