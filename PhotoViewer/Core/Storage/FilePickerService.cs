using System.Collections.Generic;
using System.Threading.Tasks;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Storage;

/// <summary>
/// 文件选择器的类型过滤项(显示名 + 扩展名列表,如 ["*.jpg"])。
/// </summary>
public sealed class FilePickFilter
{
    /// <summary>
    /// 创建过滤项。
    /// </summary>
    /// <param name="displayName">显示名。</param>
    /// <param name="extensions">扩展名模式(含通配符,如 *.jpg)。</param>
    public FilePickFilter(string displayName, IReadOnlyList<string> extensions)
    {
        DisplayName = displayName;
        Extensions = extensions;
    }

    /// <summary>显示名。</summary>
    public string DisplayName { get; }

    /// <summary>扩展名模式。</summary>
    public IReadOnlyList<string> Extensions { get; }

    /// <summary>
    /// 是否为"所有图片"综合项(平台实现用泛型图片类型:Apple UTI public.image / MIME image/*)。
    /// </summary>
    public bool IsGenericImage { get; init; }
}

/// <summary>
/// 平台文件选择器接口。由 UI 层实现,ViewModel 经 <see cref="FilePicker"/> 门面调用。
/// </summary>
public interface IFilePickerService
{
    /// <summary>
    /// 主入口是否为目录选择：触屏端为 true（空首屏与"打开"都进入目录选择），桌面端为 false。
    /// 共享层据此选择 <see cref="PickFolderAsync"/> 或 <see cref="PickFileAsync"/>，不再按操作系统判断。
    /// </summary>
    bool PreferFolderPicker => false;

    /// <summary>
    /// 弹出文件夹选择器。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <returns>用户选择的文件夹;取消返回 null。</returns>
    Task<IFolderRef?> PickFolderAsync(string title);

    /// <summary>
    /// 弹出单文件选择器。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="filters">类型过滤项。</param>
    /// <returns>用户选择的文件;取消返回 null。</returns>
    Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters);
}

/// <summary>
/// 文件选择器门面。启动期由 UI 层经 <see cref="Initialize"/> 注入实现。
/// </summary>
public static class FilePicker
{
    private static IFilePickerService? _impl;
    private static Func<IFilePickerService, bool>? s_replacementGuard;

    /// <summary>当前注入的实现；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IFilePickerService? CurrentOrNull => _impl;

    /// <summary>
    /// 安装可替换性守卫（仅由 B3 启动装配在进程启动时安装一次）：返回 false 表示等值幂等，
    /// 冻结后的非等值替换由守卫直接抛错，本门面保持旧实现。Storage 只持有委托，不反向依赖 Platform。
    /// </summary>
    /// <param name="guard">守卫；入参为待注入实现，返回是否需要写入。</param>
    internal static void InstallReplacementGuard(Func<IFilePickerService, bool> guard)
    {
        System.ArgumentNullException.ThrowIfNull(guard);
        // 首个守卫生效，后续安装不覆盖，避免运行期替换冻结判定。
        Interlocked.CompareExchange(ref s_replacementGuard, guard, null);
    }

    /// <summary>
    /// 注入 UI 层的文件选择器实现；装配冻结后拒绝替换并保持旧实现。
    /// </summary>
    /// <param name="impl">选择器实现。</param>
    public static void Initialize(IFilePickerService impl)
    {
        System.ArgumentNullException.ThrowIfNull(impl);
        var guard = Volatile.Read(ref s_replacementGuard);
        // 守卫返回 false 只表示等值幂等；冻结后的非等值替换已在守卫内抛错。
        if (guard != null && !guard(impl)) return;
        _impl = impl;
    }

    /// <summary>当前注入的实现;未初始化时抛出异常(暴露接线遗漏)。</summary>
    private static IFilePickerService Impl
        => _impl ?? throw new System.InvalidOperationException("FilePicker 未初始化:请在应用启动时调用 FilePicker.Initialize。");

    /// <summary>
    /// 主入口是否为目录选择（触屏端为 true）。未注入实现时按桌面口径返回 false。
    /// </summary>
    public static bool PreferFolderPicker => _impl?.PreferFolderPicker ?? false;

    /// <summary>
    /// 弹出文件夹选择器。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <returns>用户选择的文件夹;取消返回 null。</returns>
    public static Task<IFolderRef?> PickFolderAsync(string title) => Impl.PickFolderAsync(title);

    /// <summary>
    /// 弹出单文件选择器。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="filters">类型过滤项。</param>
    /// <returns>用户选择的文件;取消返回 null。</returns>
    public static Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
        => Impl.PickFileAsync(title, filters);
}
