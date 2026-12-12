using PhotoViewer.Apple;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.iOS.Core;
using PhotoViewer.iOS.Native;
using UIKit;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.iOS;

public class Application
{
    // This is the main entry point of the application.
    static void Main(string[] args)
    {
        // iOS 不填充托管 Main 的 args（实测为空数组），启动参数一律从 NSProcessInfo 读取。
        var launchArguments = NSProcessInfo.ProcessInfo.Arguments;

        // 数据根在最早阶段注入；崩溃取证与后续设置/数据库/日志都使用同一根。
        iOSNativeShell.InitializeAppDataRoot(launchArguments);

        // 崩溃取证最先挂载(真机间歇 SIGABRT 调查);任何托管异常落沙盒日志后再由运行时终止
        BootTrace.Install();
        BootTrace.Mark("Main enter");

        // 本地存储引用的卷画像必须早于任何引用建立：网络外置盘按卷属性归类，子项继承。
        LocalStorageProfile.Configure(AppleStorageProfileProbe.Detect);
        AppPlatformRegistry.Register(
            AppPlatformSlot.StorageProfileProbe,
            (Func<string, StorageProfile>)AppleStorageProfileProbe.Detect);

        BootTrace.Mark("args: " + string.Join(" ", launchArguments));

        // 启动 UIKit 原生壳；--native 等历史参数不再参与壳选择，传入时按普通启动参数忽略。
        BootTrace.Mark("shell: native (UIKit)");
        UIApplication.Main(args, null, typeof(iOSNativeAppDelegate));
    }
}
