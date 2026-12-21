using System.Xml.Linq;
using PhotoViewer.ViewModels.Main;

namespace CoreContractCheck;

/// <summary>
/// 构建卫生门禁：压测驱动只在 DEBUG 或压测构建中编译，共享工程版别必须由调用方显式传入，
/// 生产源码不残留退役 UI 框架的资源 URI。工程与源码按文本静态核对，共享程序集另用反射核对当前构型。
/// </summary>
internal static class BuildHygieneChecks
{
    /// <summary>压测入口使用的条件编译符号组合。</summary>
    private const string StressGuard = "DEBUG || PHOTOVIEWER_BENCHMARK";

    /// <summary>端内验收与探针入口使用的条件编译符号组合。</summary>
    private const string AcceptanceGuard = "DEBUG || PHOTOVIEWER_ACCEPTANCE";

    /// <summary>需校验纯净 Release 排除验收/探针源码的工程及生产用 StorageProfileProbe 保留项。</summary>
    private static readonly (string Project, string RequiredProbe)[] AcceptanceIsolatedProjects =
    [
        ("PhotoViewer.Mac/PhotoViewer.Mac.csproj", "AppleStorageProfileProbe.cs"),
        ("PhotoViewer.iOS/PhotoViewer.iOS.csproj", "AppleStorageProfileProbe.cs"),
        ("PhotoViewer.Windows/PhotoViewer.Windows.csproj", "WindowsStorageProfileProbe.cs"),
        ("PhotoViewer.Android/PhotoViewer.Android.csproj", "AndroidStorageProfileProbe.cs"),
        ("Tools/WindowsTypeCheck/WindowsTypeCheck.csproj", "WindowsStorageProfileProbe.cs"),
    ];

    /// <summary>各端引用核心验收运行器的生产入口；每次引用都必须落在验收守卫内。</summary>
    private static readonly (string File, string Token)[] AcceptanceReferenceFiles =
    [
        ("PhotoViewer.Mac/Native/MacNativeApplication.cs", "NativeAcceptanceRunner"),
        ("PhotoViewer.Mac/Native/MacNativeApplication.cs", "ApplePerfProbe"),
        ("PhotoViewer.iOS/Native/iOSNativeShell.cs", "iOSNativeLayoutCheck"),
        ("PhotoViewer.iOS/Native/iOSNativeShell.cs", "ApplePerfProbe"),
        ("PhotoViewer.Android/Native/AndroidNativeShell.cs", "AndroidNativeChecks"),
        ("PhotoViewer.Android/Native/AndroidNativeShell.cs", "AndroidPerfProbe"),
        ("PhotoViewer.Windows/App.xaml.cs", "WindowsPerfProbe"),
        ("PhotoViewer.Windows/App.xaml.cs", "WindowsNativeAcceptance"),
        ("PhotoViewer.Windows/Native/WindowsNativeApplication.cs", "WindowsAcceptanceFixtures"),
    ];

    /// <summary>引用压测驱动的文件；其中每次出现都必须落在压测守卫内。</summary>
    private static readonly string[] StressReferenceFiles =
    [
        "PhotoViewer/StressFlipDriver.cs",
        "PhotoViewer.Windows/App.xaml.cs",
        "PhotoViewer.Windows/Native/WindowsNativeApplication.cs",
        "PhotoViewer.Mac/Native/MacNativeApplication.cs",
        "PhotoViewer.iOS/Native/iOSNativeShell.cs",
        "PhotoViewer.iOS/Native/iOSNativeRootViewController.cs",
        "PhotoViewer.Android/Native/AndroidNativeShell.cs",
        "Tools/CoreContractCheck/StressFlipDriverChecks.cs",
        "Tools/CoreContractCheck/Program.cs",
    ];

    /// <summary>直接引用共享工程的工具工程；每个都须显式绑定并透传版别。</summary>
    private static readonly string[] EditionToolProjects =
    [
        "Tools/ColorEngineLutCheck/ColorEngineLutCheck.csproj",
        "Tools/ColorTestTool/ColorTestTool.csproj",
        "Tools/CoreContractCheck/CoreContractCheck.csproj",
        "Tools/CvDebugTool/CvDebugTool.csproj",
        "Tools/ExifTestTool/ExifTestTool.csproj",
        "Tools/HeifFastDecodeTest/HeifFastDecodeTest.csproj",
        "Tools/RawDecodeTool/RawDecodeTool.csproj",
        "Tools/SettingsDefaultsCheck/SettingsDefaultsCheck.csproj",
        "Tools/WindowsTypeCheck/WindowsTypeCheck.csproj",
    ];

    /// <summary>正式发布脚本；压测开关只用于开发与验收构型。</summary>
    private static readonly string[] ReleaseScripts =
    [
        "PhotoViewer.Windows/publish-win-x64-singlefile.ps1",
        "PhotoViewer.Mac/publish.sh",
        "PhotoViewer.iOS/publish.sh",
        "PhotoViewer.iOS/publish-testflight.sh",
        "PhotoViewer.Android/publish-android-apk.sh",
        "PhotoViewer.Android/publish-android-apk.ps1",
    ];

    /// <summary>参与产品编译的源码根目录；报告与设计文档不在扫描范围内。</summary>
    private static readonly string[] ProductionSourceRoots =
    [
        "PhotoViewer",
        "PhotoViewer.Apple",
        "PhotoViewer.Shared",
        "PhotoViewer.Heif",
        "PhotoViewer.Windows",
        "PhotoViewer.Mac",
        "PhotoViewer.iOS",
        "PhotoViewer.Android",
    ];

    public static void Run(Checks c)
    {
        var repoRoot = FindRepoRoot();
        if (repoRoot == null)
        {
            c.Fail("定位仓库根目录", "未找到含 PhotoViewer/PhotoViewer.csproj 的祖先目录");
            return;
        }

        SectionStressIsolation(c, repoRoot);
        SectionAcceptanceIsolation(c, repoRoot);
        SectionEditionBinding(c, repoRoot);
        SectionResourceUri(c, repoRoot);
    }

    private static void SectionStressIsolation(Checks c, string repoRoot)
    {
        c.Section("APP-07 压测驱动剥离");

        // 当前构型是否编译压测驱动：Debug 由 DEBUG 符号覆盖，Release 只在显式压测构建中编译。
#if DEBUG || PHOTOVIEWER_BENCHMARK
        var stressCompiled = true;
#else
        var stressCompiled = false;
#endif
        var stressType = typeof(MainViewModel).Assembly.GetType("PhotoViewer.Benchmark.StressFlipDriver", throwOnError: false);
        if (stressCompiled)
        {
            c.True("压测构型共享程序集含压测驱动", stressType != null,
                "PhotoViewer.dll 中缺少 PhotoViewer.Benchmark.StressFlipDriver");
        }
        else
        {
            c.True("正式构型共享程序集不含压测驱动", stressType == null,
                "PhotoViewer.dll 仍含 PhotoViewer.Benchmark.StressFlipDriver");
        }

        var driverSource = File.ReadAllText(Path.Combine(repoRoot, "PhotoViewer", "StressFlipDriver.cs"));
        var guardIndex = driverSource.IndexOf("#if " + StressGuard, StringComparison.Ordinal);
        var typeIndex = driverSource.IndexOf("public static class StressFlipDriver", StringComparison.Ordinal);
        var usingIndex = driverSource.IndexOf("using ", StringComparison.Ordinal);
        c.True("压测驱动源码整体受守卫包裹",
            guardIndex >= 0 && guardIndex < usingIndex && guardIndex < typeIndex
            && driverSource.TrimEnd().EndsWith("#endif", StringComparison.Ordinal),
            "StressFlipDriver.cs 的 using、类型声明与文件尾不在同一压测守卫内");
        c.True("压测驱动归位 PhotoViewer.Benchmark 命名空间",
            driverSource.Contains("namespace PhotoViewer.Benchmark;", StringComparison.Ordinal),
            "StressFlipDriver.cs 未声明 PhotoViewer.Benchmark 命名空间，压测类型会落回根命名空间");

        var buildProps = File.ReadAllText(Path.Combine(repoRoot, "Directory.Build.props"));
        c.True("压测构建开关映射 PHOTOVIEWER_BENCHMARK",
            buildProps.Contains("'$(PhotoViewerBenchmark)' == 'true'", StringComparison.Ordinal)
            && buildProps.Contains("PHOTOVIEWER_BENCHMARK", StringComparison.Ordinal),
            "根 Directory.Build.props 未把 -p:PhotoViewerBenchmark=true 映射到 PHOTOVIEWER_BENCHMARK");

        var unguarded = new List<string>();
        foreach (var relative in StressReferenceFiles)
        {
            var path = Path.Combine(repoRoot, relative);
            if (!File.Exists(path))
            {
                unguarded.Add(relative + "（文件缺失）");
                continue;
            }

            var depth = 0;
            var guardDepth = -1;
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                var code = lines[index].TrimStart();
                if (code.StartsWith("#if", StringComparison.Ordinal))
                {
                    if (guardDepth < 0 && code.Contains(StressGuard, StringComparison.Ordinal))
                        guardDepth = depth;
                    depth++;
                    continue;
                }

                if (code.StartsWith("#endif", StringComparison.Ordinal))
                {
                    depth--;
                    if (guardDepth == depth) guardDepth = -1;
                    continue;
                }

                if (code.StartsWith("#else", StringComparison.Ordinal) || code.StartsWith("#elif", StringComparison.Ordinal))
                {
                    if (guardDepth == depth - 1) guardDepth = -1;
                    continue;
                }

                if (guardDepth < 0 && lines[index].Contains("StressFlipDriver", StringComparison.Ordinal))
                    unguarded.Add($"{relative}:{index + 1}");
            }
        }

        c.Equal("压测入口全部位于 DEBUG/压测守卫内", 0, unguarded.Count);
        if (unguarded.Count > 0)
            c.Fail("未受守卫的压测入口", string.Join("、", unguarded.Take(8)));

        var publishingOffenders = ReleaseScripts
            .Where(relative => File.Exists(Path.Combine(repoRoot, relative)))
            .Where(relative => File.ReadAllText(Path.Combine(repoRoot, relative))
                .Contains("PhotoViewerBenchmark", StringComparison.Ordinal))
            .ToArray();
        c.Equal("正式发布脚本不启用压测构建", 0, publishingOffenders.Length);
        if (publishingOffenders.Length > 0)
            c.Fail("发布脚本压测开关", string.Join("、", publishingOffenders));
    }

    private static void SectionAcceptanceIsolation(Checks c, string repoRoot)
    {
        c.Section("APP-07 端内验收与探针剥离");

        var buildProps = File.ReadAllText(Path.Combine(repoRoot, "Directory.Build.props"));
        c.True("验收构建开关映射 PHOTOVIEWER_ACCEPTANCE",
            buildProps.Contains("'$(PhotoViewerAcceptance)' == 'true'", StringComparison.Ordinal)
            && buildProps.Contains("PHOTOVIEWER_ACCEPTANCE", StringComparison.Ordinal),
            "根 Directory.Build.props 未把 -p:PhotoViewerAcceptance=true 映射到 PHOTOVIEWER_ACCEPTANCE");

        var missingIsolation = new List<string>();
        var wronglyRemovedProbes = new List<string>();
        foreach (var (relativeProject, requiredProbe) in AcceptanceIsolatedProjects)
        {
            var projectPath = Path.Combine(repoRoot, relativeProject);
            if (!File.Exists(projectPath))
            {
                missingIsolation.Add(relativeProject + "（文件缺失）");
                continue;
            }

            var doc = XDocument.Load(projectPath);
            var acceptanceGroups = doc.Descendants()
                .Where(element => element.Name.LocalName == "ItemGroup")
                .Where(element => ((string?)element.Attribute("Condition")) is { } condition
                    && condition.Contains("'$(Configuration)' != 'Debug'", StringComparison.Ordinal)
                    && condition.Contains("'$(PhotoViewerAcceptance)' != 'true'", StringComparison.Ordinal))
                .ToArray();

            var removedItems = acceptanceGroups
                .SelectMany(group => group.Elements().Where(e => e.Name.LocalName == "Compile"))
                .Select(e => (string?)e.Attribute("Remove"))
                .Where(remove => !string.IsNullOrWhiteSpace(remove))
                .ToArray();

            if (removedItems.Length == 0) missingIsolation.Add(relativeProject);
            if (removedItems.Any(item => item!.Contains(requiredProbe, StringComparison.OrdinalIgnoreCase)))
                wronglyRemovedProbes.Add($"{relativeProject}（误排除 {requiredProbe}）");
        }

        c.Equal("四端头工程与类型检查均具备纯净 Release 验收排除块", 0, missingIsolation.Count);
        if (missingIsolation.Count > 0)
            c.Fail("缺少验收剥离工程", string.Join("、", missingIsolation));

        c.Equal("纯净 Release 保留各端生产存储画像探测器", 0, wronglyRemovedProbes.Count);
        if (wronglyRemovedProbes.Count > 0)
            c.Fail("误排除生产探测器", string.Join("、", wronglyRemovedProbes));

        var unguarded = new List<string>();
        foreach (var (relative, token) in AcceptanceReferenceFiles)
        {
            var path = Path.Combine(repoRoot, relative);
            if (!File.Exists(path))
            {
                unguarded.Add(relative + "（文件缺失）");
                continue;
            }

            var depth = 0;
            var guardDepth = -1;
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                var code = lines[index].TrimStart();
                if (code.StartsWith("#if", StringComparison.Ordinal))
                {
                    if (guardDepth < 0 && code.Contains(AcceptanceGuard, StringComparison.Ordinal))
                        guardDepth = depth;
                    depth++;
                    continue;
                }

                if (code.StartsWith("#endif", StringComparison.Ordinal))
                {
                    depth--;
                    if (guardDepth == depth) guardDepth = -1;
                    continue;
                }

                if (code.StartsWith("#else", StringComparison.Ordinal) || code.StartsWith("#elif", StringComparison.Ordinal))
                {
                    if (guardDepth == depth - 1) guardDepth = -1;
                    continue;
                }

                if (guardDepth < 0 && lines[index].Contains(token, StringComparison.Ordinal))
                    unguarded.Add($"{relative}:{index + 1} ({token})");
            }
        }

        c.Equal("端内验收与探针入口全部位于 DEBUG/验收守卫内", 0, unguarded.Count);
        if (unguarded.Count > 0)
            c.Fail("未受守卫的验收入口", string.Join("、", unguarded.Take(8)));
    }

    private static void SectionEditionBinding(Checks c, string repoRoot)
    {
        c.Section("ARCH-05 版别显式传入");

        var sharedProject = XDocument.Load(Path.Combine(repoRoot, "PhotoViewer", "PhotoViewer.csproj"));
        var implicitDefault = sharedProject.Descendants()
            .Where(element => element.Name.LocalName == "PhotoViewerEdition")
            .Any(element => (string?)element.Attribute("Condition") is { } condition
                && condition.Contains("== ''", StringComparison.Ordinal));
        c.True("共享工程无隐式版别默认值", !implicitDefault,
            "PhotoViewer.csproj 仍存在空值回落默认版别");

        var editionError = sharedProject.Descendants()
            .Where(element => element.Name.LocalName == "Error")
            .Any(element => ((string?)element.Attribute("Text"))?
                .Contains("PhotoViewerEdition=standard", StringComparison.Ordinal) == true);
        c.True("共享工程缺版别或值非法时构建报错", editionError,
            "PhotoViewer.csproj 未在构建期校验 PhotoViewerEdition");

        var offenders = new List<string>();
        foreach (var relative in EditionToolProjects)
        {
            var path = Path.Combine(repoRoot, relative);
            if (!File.Exists(path))
            {
                offenders.Add(relative + "（文件缺失）");
                continue;
            }

            var project = XDocument.Load(path);
            var reference = project.Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "ProjectReference"
                    && ((string?)element.Attribute("Include"))?
                        .Contains("PhotoViewer.csproj", StringComparison.Ordinal) == true);
            var passesEdition = ((string?)reference?.Attribute("AdditionalProperties"))?
                .Contains("PhotoViewerEdition=", StringComparison.Ordinal) == true;
            var bindsEdition = project.Descendants()
                .Any(element => element.Name.LocalName == "PhotoViewerEdition");
            if (reference == null || !passesEdition || !bindsEdition) offenders.Add(relative);
        }

        c.Equal("工具工程显式绑定并透传共享工程版别", 0, offenders.Count);
        if (offenders.Count > 0)
            c.Fail("版别绑定缺失工程", string.Join("、", offenders));
    }

    private static void SectionResourceUri(Checks c, string repoRoot)
    {
        c.Section("AI-07 生产源码无退役资源 URI");

        var offenders = new List<string>();
        foreach (var relativeRoot in ProductionSourceRoots)
        {
            var sourceRoot = Path.Combine(repoRoot, relativeRoot);
            if (!Directory.Exists(sourceRoot)) continue;

            foreach (var file in EnumerateSourceFiles(sourceRoot))
            {
                var lines = File.ReadAllLines(file);
                for (var index = 0; index < lines.Length; index++)
                {
                    if (lines[index].Contains("avares://", StringComparison.Ordinal))
                        offenders.Add($"{Path.GetRelativePath(repoRoot, file)}:{index + 1}");
                }
            }
        }

        c.Equal("生产源码无 avares:// 资源 URI", 0, offenders.Count);
        if (offenders.Count > 0)
            c.Fail("avares:// 残留位置", string.Join("、", offenders.Take(8)));
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" or ".git") continue;
                pending.Push(child);
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
        }
    }

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory != null; depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PhotoViewer", "PhotoViewer.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }

        return File.Exists(Path.Combine("PhotoViewer", "PhotoViewer.csproj"))
            ? Path.GetFullPath(".")
            : null;
    }
}
