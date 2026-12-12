using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;

namespace CoreContractCheck;

/// <summary>
/// ARCH-01 编译产物命名空间依赖门禁：直接读取实际加载的 <c>PhotoViewer.dll</c> 元数据，
/// 覆盖类型基类、接口、字段、方法/属性/事件签名、泛型约束、自定义特性、方法体 IL 与 catch 类型，
/// 按 <c>Design/backend/00-architecture.md §1</c> 的 B0–B4 归属表校验跨层方向与同层无环，
/// 并以双刃棘轮白名单锁住当前基线违规：新违规失败，已消失的旧条目同样失败。
/// </summary>
internal static class ArchitectureDependencyChecks
{
    private enum Layer
    {
        B0 = 0,
        B1 = 1,
        B2 = 2,
        B3 = 3,
        B4 = 4,
    }

    /// <summary>命名空间归属；父命名空间默认覆盖子命名空间，根 PhotoViewer / PhotoViewer.Core 仅精确匹配。</summary>
    private sealed record NamespaceRule(string Namespace, Layer Layer, bool IncludesSubnamespaces = true);

    private static readonly NamespaceRule[] NamespaceRegistry =
    [
        new("PhotoViewer.Core.Design", Layer.B0),
        new("PhotoViewer.Core.Platform", Layer.B0),
        new("PhotoViewer.Core.Diagnostics", Layer.B0),
        new("PhotoViewer.Core.Storage", Layer.B0),
        new("PhotoViewer.Core.Identity", Layer.B0),
        new("PhotoViewer.Core.Imaging", Layer.B0),
        new("PhotoViewer.Core.Input", Layer.B0),

        new("PhotoViewer.Core.Storage.IO", Layer.B1),
        new("PhotoViewer.Core.Memory", Layer.B1),
        new("PhotoViewer.Core.Database", Layer.B1),
        new("PhotoViewer.Core.Settings", Layer.B1),
        new("PhotoViewer.Core.Color", Layer.B1),
        new("PhotoViewer.Core.Decoding", Layer.B1),
        new("PhotoViewer.Core.Decoding.Heif", Layer.B1),
        new("PhotoViewer.Core.Exif", Layer.B1),

        new("PhotoViewer.Core.Library", Layer.B2),
        new("PhotoViewer.Core.Image", Layer.B2),
        new("PhotoViewer.Core.Rating", Layer.B2),
        new("PhotoViewer.Core.Rating.Sync", Layer.B2),
        new("PhotoViewer.Core.AI", Layer.B2),

        new("PhotoViewer.ViewModels", Layer.B3),
        new("PhotoViewer.ViewModels.Hosting", Layer.B3),

        new("PhotoViewer.Apple", Layer.B4),
        new("PhotoViewer.Shared", Layer.B4),
        new("PhotoViewer.Heif", Layer.B4),

        // 压测驱动器只在 Debug 与压测构建中参与编译，根命名空间登记随构型保留。
#if DEBUG || PHOTOVIEWER_BENCHMARK
        new("PhotoViewer", Layer.B4, IncludesSubnamespaces: false),
#endif
    ];

    /// <summary>根 <c>PhotoViewer.Core</c> 不承载类型。</summary>
    private static readonly string[] BaselineRootCoreTypes = [];

    /// <summary>根 PhotoViewer 的现存类型清单；仅在压测驱动器参与编译的构型下存在。</summary>
    private static readonly string[] BaselineRootTypes =
    [
#if DEBUG || PHOTOVIEWER_BENCHMARK
        "PhotoViewer.StressFlipDriver",
        "PhotoViewer.StressFlipMode",
        "PhotoViewer.StressFlipStep",
#endif
    ];

    /// <summary>
    /// 当前基线的跨层逆向 / 同层环边；模块级条目按命名空间对登记，随重构只缩不扩。
    /// 仅 DINO 专属类型才会触发的条目须放进 <c>#if PHOTOVIEWER_DINO</c>，避免标准版误报陈旧。
    /// B3 子视图模型经窄端口向组合根发请求，命名空间边无登记项。
    /// </summary>
    private static readonly NamespaceAllowance[] BaselineNamespaceAllowances = [];

    /// <summary>精确到类型对的棘轮边：源类型 → 目标类型；根与非根命名空间都先按类型对匹配。</summary>
    private static readonly TypePairAllowance[] BaselineTypePairAllowances = [];

    public static void Run(Checks c)
    {
        c.Section("ARCH-01 编译产物命名空间依赖门禁");
        var context = new ScanContext();
        try
        {
            RunNegativeSelfTests(c);

            var scan = Scan(context);
            var report = Validate(
                scan,
                NamespaceRegistry,
                BaselineRootCoreTypes,
                BaselineRootTypes,
                BaselineNamespaceAllowances,
                BaselineTypePairAllowances);

            Report(c, "未登记命名空间", report.UnregisteredNamespaces,
                report.UnregisteredNamespaces.Count == 0 ? "全部 PhotoViewer.* 命名空间均已登记归属" : "新增命名空间须先登记层级");
            Report(c, "根命名空间类型清单", report.RootTypeViolations,
                report.RootTypeViolations.Count == 0 ? "根 PhotoViewer.Core 与 PhotoViewer 类型均在棘轮清单内" : "根命名空间出现未登记类型或旧白名单已失效");
            Report(c, "跨层逆向依赖", report.ReverseDependencies,
                report.ReverseDependencies.Count == 0 ? "无 B(n)→B(更高层) 逆向引用" : "存在未登记或已登记待清除的逆向依赖");
            Report(c, "同层命名空间成环", report.CycleDependencies,
                report.CycleDependencies.Count == 0 ? "同层命名空间依赖图无环" : "同层命名空间依赖图存在强连通分量");
            Report(c, "棘轮白名单陈旧条目", report.StaleAllowances,
                report.StaleAllowances.Count == 0 ? "白名单与现存违规一一对应" : "已修复的旧条目仍留在白名单");

            Console.WriteLine($"  扫描统计：{scan.Namespaces.Count} 个命名空间 / {scan.Edges.Count} 条类型级依赖（源类型→目标类型已归并） / "
                + $"{report.UsedNamespaceAllowances}/{BaselineNamespaceAllowances.Length} 条命名空间白名单命中 / "
                + $"{report.UsedTypePairAllowances}/{BaselineTypePairAllowances.Length} 条类型对白名单命中 / "
                + $"{BaselineRootCoreTypes.Length} 个根 Core 类型 / {BaselineRootTypes.Length} 个根类型");
            ViewModelBoundaryChecks(c);
            ViewModelNamespaceEdgeChecks(c, scan);
            RatingCoordinatorBoundaryChecks(c, scan);
        }
        catch (Exception exception)
        {
            c.Fail("ARCH-01 门禁执行",
                $"源类型 {context.SourceType}，引用种类 {context.Reason}，位置 {context.Detail}：{exception}");
        }
    }

    private static void Report(Checks c, string item, IReadOnlyList<string> details, string passDetail)
    {
        if (details.Count == 0)
        {
            c.Pass($"{item}（{passDetail}）");
            return;
        }

        c.Fail(item, $"{details.Count} 项：" + details[0]);
        foreach (var detail in details.Skip(1))
            Console.WriteLine("       " + detail);
    }

    /// <summary>
    /// APP-03 视图模型端口边界：主屏组合根单向持有子视图模型，子视图模型只经窄端口回请求。
    /// 指定子视图模型不得持有 <c>MainViewModel</c> 字段/属性/构造参数；文件栏与工具页的声明成员不得回引主屏命名空间。
    /// </summary>
    private static void ViewModelBoundaryChecks(Checks c)
    {
        c.Section("APP-03 ViewModel 端口边界");
        var assembly = typeof(PhotoViewer.Core.Memory.MemoryGovernor).Assembly;
        var shell = assembly.GetType("PhotoViewer.ViewModels.Main.MainViewModel", throwOnError: false);
        if (shell is null)
        {
            c.Fail("主屏组合根类型存在性", "程序集内找不到 PhotoViewer.ViewModels.Main.MainViewModel");
            return;
        }

        var shellOwned = new List<string>
        {
            "PhotoViewer.ViewModels.Main.FolderViewModel",
            "PhotoViewer.ViewModels.Tools.ToolsViewModel",
            "PhotoViewer.ViewModels.Main.File.ThumbnailListViewModel",
        };
        var ported = new List<string>
        {
            "PhotoViewer.ViewModels.Main.File.FileViewModel",
            "PhotoViewer.ViewModels.Main.File.FilterBarViewModel",
            "PhotoViewer.ViewModels.Main.File.ThumbnailListViewModel",
            "PhotoViewer.ViewModels.Main.File.PrefetchBrowseSource",
            "PhotoViewer.ViewModels.Tools.ToolsViewModel",
            "PhotoViewer.ViewModels.Tools.RatingSyncViewModel",
        };
#if PHOTOVIEWER_DINO
        shellOwned.Add("PhotoViewer.ViewModels.Main.File.SimilarityPanelViewModel");
        ported.Add("PhotoViewer.ViewModels.Main.File.SimilarityPanelViewModel");
#endif

        foreach (var name in shellOwned)
        {
            var type = assembly.GetType(name, throwOnError: false);
            if (type is null)
            {
                c.Fail($"{name} 端口边界", "程序集内找不到该类型（分版排除或已改名）");
                continue;
            }

            var field = DeclaredFields(type).FirstOrDefault(member => member.FieldType == shell);
            var property = type
                .GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(member => member.PropertyType == shell);
            var parameter = type
                .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SelectMany(constructor => constructor.GetParameters())
                .FirstOrDefault(member => member.ParameterType == shell);

            c.True($"{type.Name} 不持有 MainViewModel 成员",
                field is null && property is null,
                field is not null ? $"字段 {field.Name}" : property is not null ? $"属性 {property.Name}" : string.Empty);
            c.True($"{type.Name} 构造参数不含 MainViewModel",
                parameter is null,
                parameter is null ? string.Empty : $"参数 {parameter.Name}");
        }

        foreach (var name in ported)
        {
            var type = assembly.GetType(name, throwOnError: false);
            if (type is null)
            {
                c.Fail($"{name} 端口边界", "程序集内找不到该类型（分版排除或已改名）");
                continue;
            }

            var offenders = ReferencedTypes(type)
                .Where(reference => IsShellNamespace(reference.Namespace, type.Namespace))
                .Select(reference => reference.FullName ?? reference.Name)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            c.True($"{type.Name} 不回引主屏命名空间", offenders.Length == 0, string.Join(", ", offenders));
        }
    }

    /// <summary>
    /// APP-03 主屏命名空间反向边：文件栏与工具页到主屏本体的类型边必须为零（直接读扫描结果，不依赖成环间接证据）。
    /// </summary>
    private static void ViewModelNamespaceEdgeChecks(Checks c, ScanResult scan)
    {
        c.Section("APP-03 主屏命名空间反向边");
        foreach (var source in new[] { "PhotoViewer.ViewModels.Main.File", "PhotoViewer.ViewModels.Tools" })
        {
            var edges = scan.Edges
                .Where(edge => edge.SourceNamespace == source
                    && edge.TargetNamespace == "PhotoViewer.ViewModels.Main")
                .Select(edge => $"{edge.SourceType} → {edge.TargetType}")
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            c.True($"{source} → PhotoViewer.ViewModels.Main 类型边为 0",
                edges.Length == 0,
                edges.Length == 0 ? string.Empty : string.Join(", ", edges));
        }
    }

    /// <summary>
    /// APP-03 / RSYNC-05 评分协调器边界：`Core.Rating` 只向下依赖数据与文件层，不引用 `Core.AI` 或界面层。
    /// 同层 B2 之间的引用不会形成环时也能通过命名空间门禁，因此在此单独锁死。
    /// </summary>
    private static void RatingCoordinatorBoundaryChecks(Checks c, ScanResult scan)
    {
        c.Section("APP-03 评分协调器边界");
        var violations = scan.Edges
            .Where(edge => IsRatingNamespace(edge.SourceNamespace)
                && (edge.TargetNamespace == "PhotoViewer.Core.AI"
                    || edge.TargetNamespace.StartsWith("PhotoViewer.ViewModels", StringComparison.Ordinal)))
            .Select(edge => $"{edge.SourceType} → {edge.TargetType}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        c.True("Core.Rating 仅向下依赖（Core.AI 与界面层零引用）", violations.Length == 0, string.Join(", ", violations));
    }

    private static bool IsRatingNamespace(string value)
        => value is "PhotoViewer.Core.Rating" or "PhotoViewer.Core.Rating.Sync";

    private static IEnumerable<FieldInfo> DeclaredFields(Type type)
        => type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

    /// <summary>声明成员（字段/属性/构造参数/方法签名）直接引用的类型，含泛型实参与数组元素类型。</summary>
    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        const BindingFlags declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        foreach (var field in DeclaredFields(type))
            foreach (var reference in Flatten(field.FieldType)) yield return reference;

        foreach (var property in type.GetProperties(declared))
            foreach (var reference in Flatten(property.PropertyType)) yield return reference;

        foreach (var constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var parameter in constructor.GetParameters())
                foreach (var reference in Flatten(parameter.ParameterType)) yield return reference;

        foreach (var method in type.GetMethods(declared))
        {
            if (method.IsSpecialName) continue;
            foreach (var reference in Flatten(method.ReturnType)) yield return reference;
            foreach (var parameter in method.GetParameters())
                foreach (var reference in Flatten(parameter.ParameterType)) yield return reference;
        }
    }

    private static IEnumerable<Type> Flatten(Type type)
    {
        if (type.HasElementType && type.GetElementType() is { } element)
        {
            foreach (var reference in Flatten(element)) yield return reference;
        }
        else
        {
            yield return type;
        }

        if (!type.IsGenericType) yield break;
        foreach (var argument in type.GetGenericArguments())
            foreach (var reference in Flatten(argument)) yield return reference;
    }

    /// <summary>
    /// 文件栏（Main.File）不得引用主屏命名空间本体；工具页（Tools）不得引用主屏命名空间及其子命名空间。
    /// </summary>
    private static bool IsShellNamespace(string? referenced, string? declaring)
    {
        if (referenced is null) return false;
        if (referenced == "PhotoViewer.ViewModels.Main") return true;
        if (declaring?.StartsWith("PhotoViewer.ViewModels.Main.", StringComparison.Ordinal) == true) return false;
        return referenced.StartsWith("PhotoViewer.ViewModels.Main.", StringComparison.Ordinal);
    }

    // ---- 扫描 ----

    private sealed record TypeEdge(string SourceNamespace, string SourceType, string TargetNamespace, string TargetType, string Reason);

    private sealed record ScanResult(
        SortedSet<string> Namespaces,
        SortedSet<string> RootCoreTypes,
        SortedSet<string> RootTypes,
        HashSet<TypeEdge> Edges);

    /// <summary>扫描失败时由最外层统一报告：记录最近一次源类型、引用种类与具体成员，便于定位漏扫/解码失败。</summary>
    private sealed class ScanContext
    {
        public string SourceType { get; private set; } = "（未进入类型扫描）";
        public string Reason { get; private set; } = "元数据读取";
        public string Detail { get; private set; } = "（无）";

        public void Set(string sourceType, string reason, string detail = "（无）")
        {
            SourceType = sourceType;
            Reason = reason;
            Detail = detail;
        }
    }

    private static ScanResult Scan(ScanContext context)
    {
        var location = typeof(PhotoViewer.Core.Memory.MemoryGovernor).Assembly.Location;
        context.Set("（程序集）", "元数据读取", location);
        if (string.IsNullOrEmpty(location) || !File.Exists(location))
            throw new FileNotFoundException("找不到实际加载的 PhotoViewer.dll", location);
#if PHOTOVIEWER_DINO
        const string edition = "ai";
#else
        const string edition = "standard";
#endif
        Console.WriteLine($"  扫描程序集（{edition}）：{location}");

        var namespaces = new SortedSet<string>(StringComparer.Ordinal);
        var rootCoreTypes = new SortedSet<string>(StringComparer.Ordinal);
        var rootTypes = new SortedSet<string>(StringComparer.Ordinal);
        var edges = new HashSet<TypeEdge>();

        using var stream = File.OpenRead(location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var scanner = new MetadataScanner(reader, pe, namespaces, rootCoreTypes, rootTypes, edges, context);
        scanner.Scan();

        // 同一类型对可能由多个签名/IL 位置引用，按源类型→目标类型归并，保留首个引用位置作为证据。
        var deduplicatedEdges = edges
            .GroupBy(static edge => (edge.SourceType, edge.TargetType))
            .Select(static group => group.First())
            .ToHashSet();
        return new ScanResult(namespaces, rootCoreTypes, rootTypes, deduplicatedEdges);
    }

    private sealed class MetadataScanner
    {
        private static readonly Dictionary<ushort, OpCode> OpCodeByValue = BuildOpCodeMap();

        private readonly MetadataReader _reader;
        private readonly PEReader _pe;
        private readonly SortedSet<string> _namespaces;
        private readonly SortedSet<string> _rootCoreTypes;
        private readonly SortedSet<string> _rootTypes;
        private readonly HashSet<TypeEdge> _edges;
        private readonly ScanContext _context;

        public MetadataScanner(
            MetadataReader reader,
            PEReader pe,
            SortedSet<string> namespaces,
            SortedSet<string> rootCoreTypes,
            SortedSet<string> rootTypes,
            HashSet<TypeEdge> edges,
            ScanContext context)
        {
            _reader = reader;
            _pe = pe;
            _namespaces = namespaces;
            _rootCoreTypes = rootCoreTypes;
            _rootTypes = rootTypes;
            _edges = edges;
            _context = context;
        }

        private static Dictionary<ushort, OpCode> BuildOpCodeMap()
        {
            var map = new Dictionary<ushort, OpCode>();
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                if (field.GetValue(null) is OpCode opCode)
                    map[(ushort)opCode.Value] = opCode;
            return map;
        }

        public void Scan()
        {
            foreach (var handle in _reader.TypeDefinitions)
            {
                _context.Set($"（类型定义 0x{MetadataTokens.GetToken(handle):X8}）", "类型声明");
                var definition = _reader.GetTypeDefinition(handle);
                var ns = NamespaceOf(handle);
                if (!IsPhotoViewerNamespace(ns)) continue;

                _namespaces.Add(ns);
                var sourceType = OuterTypeName(handle);
                _context.Set(sourceType, "类型声明");
                if (ns == "PhotoViewer.Core" && definition.GetDeclaringType().IsNil) _rootCoreTypes.Add(sourceType);
                if (ns == "PhotoViewer" && definition.GetDeclaringType().IsNil) _rootTypes.Add(sourceType);

                Record(sourceType, definition.BaseType, "基类");
                foreach (var implementationHandle in definition.GetInterfaceImplementations())
                    Record(sourceType, _reader.GetInterfaceImplementation(implementationHandle).Interface, "接口实现");

                foreach (var fieldHandle in definition.GetFields())
                {
                    var field = _reader.GetFieldDefinition(fieldHandle);
                    _context.Set(sourceType, "字段", _reader.GetString(field.Name));
                    field.DecodeSignature(new SignatureCollector(this, sourceType, "字段"), genericContext: null);
                    RecordAttributes(sourceType, field.GetCustomAttributes());
                }

                foreach (var methodHandle in definition.GetMethods())
                {
                    var method = _reader.GetMethodDefinition(methodHandle);
                    var methodName = _reader.GetString(method.Name);
                    _context.Set(sourceType, "方法签名", methodName);
                    method.DecodeSignature(new SignatureCollector(this, sourceType, "方法签名"), genericContext: null);
                    foreach (var parameterHandle in method.GetParameters())
                    {
                        _context.Set(sourceType, "参数自定义特性", methodName);
                        RecordAttributes(sourceType, _reader.GetParameter(parameterHandle).GetCustomAttributes());
                    }

                    _context.Set(sourceType, "泛型约束", methodName);
                    RecordGenericConstraints(sourceType, method.GetGenericParameters());
                    _context.Set(sourceType, "方法自定义特性", methodName);
                    RecordAttributes(sourceType, method.GetCustomAttributes());
                    RecordIl(sourceType, method);
                }

                foreach (var propertyHandle in definition.GetProperties())
                {
                    var property = _reader.GetPropertyDefinition(propertyHandle);
                    _context.Set(sourceType, "属性签名", _reader.GetString(property.Name));
                    property.DecodeSignature(new SignatureCollector(this, sourceType, "属性签名"), genericContext: null);
                    RecordAttributes(sourceType, property.GetCustomAttributes());
                }

                foreach (var eventHandle in definition.GetEvents())
                {
                    var @event = _reader.GetEventDefinition(eventHandle);
                    _context.Set(sourceType, "事件签名", _reader.GetString(@event.Name));
                    Record(sourceType, @event.Type, "事件签名");
                    RecordAttributes(sourceType, @event.GetCustomAttributes());
                }

                _context.Set(sourceType, "泛型约束");
                RecordGenericConstraints(sourceType, definition.GetGenericParameters());
                _context.Set(sourceType, "类型自定义特性");
                RecordAttributes(sourceType, definition.GetCustomAttributes());
            }
        }

        private void RecordGenericConstraints(string sourceType, GenericParameterHandleCollection parameters)
        {
            foreach (var parameterHandle in parameters)
            {
                var parameter = _reader.GetGenericParameter(parameterHandle);
                foreach (var constraintHandle in parameter.GetConstraints())
                    Record(sourceType, _reader.GetGenericParameterConstraint(constraintHandle).Type, "泛型约束");
                RecordAttributes(sourceType, parameter.GetCustomAttributes());
            }
        }

        private void RecordAttributes(string sourceType, CustomAttributeHandleCollection attributes)
        {
            foreach (var attributeHandle in attributes)
            {
                var attribute = _reader.GetCustomAttribute(attributeHandle);
                var token = MetadataTokens.GetToken(attributeHandle);
                _context.Set(sourceType, "自定义特性", $"attribute 0x{token:X8}");
                Record(sourceType, attribute.Constructor, "自定义特性");
                _context.Set(sourceType, "自定义特性参数", $"attribute 0x{token:X8}");
                attribute.DecodeValue(new AttributeCollector(this, sourceType));
            }
        }

        private void RecordIl(string sourceType, MethodDefinition method)
        {
            if (method.RelativeVirtualAddress == 0) return;

            var methodName = _reader.GetString(method.Name);
            _context.Set(sourceType, "方法体 IL", methodName);
            var body = _pe.GetMethodBody(method.RelativeVirtualAddress);

            if (!body.LocalSignature.IsNil)
            {
                _context.Set(sourceType, "局部变量签名", methodName);
                _reader.GetStandaloneSignature(body.LocalSignature)
                    .DecodeLocalSignature(new SignatureCollector(this, sourceType, "局部变量"), genericContext: null);
            }

            _context.Set(sourceType, "方法体 IL", methodName);
            foreach (var region in body.ExceptionRegions)
                if (!region.CatchType.IsNil)
                    Record(sourceType, region.CatchType, "catch 类型");

            _context.Set(sourceType, "方法体 IL", methodName);
            var il = body.GetILBytes()
                ?? throw new InvalidOperationException($"方法 {methodName} 的 IL 字节为空。");

            int offset = 0;
            while (offset < il.Length)
            {
                int opcodeOffset = offset;
                ushort value = il[offset++];
                if (value == 0xFE)
                {
                    if (offset >= il.Length)
                        throw new InvalidOperationException($"IL_{opcodeOffset:X4}: 0xFE 前缀后缺少操作码。");
                    value = (ushort)(0xFE00 | il[offset++]);
                }

                if (!OpCodeByValue.TryGetValue(value, out var opCode))
                    throw new InvalidOperationException($"IL_{opcodeOffset:X4}: 未知操作码 0x{value:X4}。");

                switch (opCode.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                    case OperandType.ShortInlineBrTarget:
                        offset += 1;
                        break;
                    case OperandType.InlineVar:
                        offset += 2;
                        break;
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineString:
                        offset += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        if (offset + 4 > il.Length)
                            throw new InvalidOperationException($"IL_{opcodeOffset:X4}: {opCode.Name} 的跳转表长度被截断。");
                        int count = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset));
                        long switchEnd = offset + 4L + 4L * count;
                        if (count < 0 || switchEnd > il.Length)
                            throw new InvalidOperationException($"IL_{opcodeOffset:X4}: {opCode.Name} 的跳转表长度 {count} 越界。");
                        offset = (int)switchEnd;
                        break;
                    case OperandType.InlineType:
                    case OperandType.InlineMethod:
                    case OperandType.InlineField:
                    case OperandType.InlineTok:
                    case OperandType.InlineSig:
                        if (offset + 4 > il.Length)
                            throw new InvalidOperationException($"IL_{opcodeOffset:X4}: {opCode.Name} 的元数据 token 被截断。");
                        int token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset));
                        offset += 4;
                        if (token == 0)
                            throw new InvalidOperationException($"IL_{opcodeOffset:X4}: {opCode.Name} 的元数据 token 为 0。");
                        RecordToken(sourceType, token, "IL 引用");
                        break;
                    default:
                        throw new InvalidOperationException($"IL_{opcodeOffset:X4}: 未实现的操作数类型 {opCode.OperandType}（{opCode.Name}）。");
                }

                if (offset > il.Length)
                    throw new InvalidOperationException($"IL_{opcodeOffset:X4}: {opCode.Name} 的操作数越出 IL 字节范围。");
            }
        }

        public void Record(string sourceType, EntityHandle handle, string reason, int depth = 0)
        {
            if (handle.IsNil) return;
            if (depth > 64)
                throw new InvalidOperationException($"元数据引用递归超过 64 层（源类型 {sourceType}，引用种类 {reason}）。");

            _context.Set(sourceType, reason);
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    RecordType(sourceType, OuterTypeName((TypeDefinitionHandle)handle), reason, depth);
                    break;
                case HandleKind.TypeReference:
                    RecordTypeReference(sourceType, (TypeReferenceHandle)handle, reason, depth);
                    break;
                case HandleKind.TypeSpecification:
                    _reader.GetTypeSpecification((TypeSpecificationHandle)handle)
                        .DecodeSignature(new SignatureCollector(this, sourceType, reason), genericContext: null);
                    break;
                case HandleKind.MemberReference:
                    var member = _reader.GetMemberReference((MemberReferenceHandle)handle);
                    Record(sourceType, member.Parent, reason, depth + 1);
                    if (member.GetKind() == MemberReferenceKind.Method)
                        member.DecodeMethodSignature(new SignatureCollector(this, sourceType, reason), genericContext: null);
                    else
                        member.DecodeFieldSignature(new SignatureCollector(this, sourceType, reason), genericContext: null);
                    break;
                case HandleKind.MethodDefinition:
                    Record(sourceType, _reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(), reason, depth + 1);
                    break;
                case HandleKind.FieldDefinition:
                    Record(sourceType, _reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType(), reason, depth + 1);
                    break;
                case HandleKind.MethodSpecification:
                    var specification = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    Record(sourceType, specification.Method, reason, depth + 1);
                    specification.DecodeSignature(new SignatureCollector(this, sourceType, reason), genericContext: null);
                    break;
                case HandleKind.StandaloneSignature:
                    _reader.GetStandaloneSignature((StandaloneSignatureHandle)handle)
                        .DecodeMethodSignature(new SignatureCollector(this, sourceType, reason), genericContext: null);
                    break;
                case HandleKind.ModuleReference:
                    // 全局成员引用只有模块作用域，没有可归属的类型依赖。
                    break;
                default:
                    throw new InvalidOperationException($"未处理的元数据句柄类型 {handle.Kind}（源类型 {sourceType}，引用种类 {reason}）。");
            }
        }

        private void RecordToken(string sourceType, int token, string reason)
        {
            _context.Set(sourceType, reason, $"token 0x{token:X8}");
            Record(sourceType, MetadataTokens.EntityHandle(token), reason);
        }

        private void RecordTypeReference(string sourceType, TypeReferenceHandle handle, string reason, int depth)
        {
            var ns = TypeReferenceNamespace(handle);
            if (!IsPhotoViewerNamespace(ns)) return;
            var name = TypeReferenceFullName(handle);
            RecordType(sourceType, ns.Length == 0 ? name : ns + "." + name, reason, depth, ns);
        }

        public void RecordNamedType(string sourceType, string typeName, string reason)
        {
            // System.Type 特性参数以序列化字符串承载，可能含泛型实参、数组与程序集限定；
            // 提取其中全部 PhotoViewer.* 类型名，避免因 '[' 等结构直接跳过。
            int index = 0;
            while ((index = typeName.IndexOf("PhotoViewer.", index, StringComparison.Ordinal)) >= 0)
            {
                int end = index;
                while (end < typeName.Length && IsTypeNameCharacter(typeName[end])) end++;

                var name = typeName[index..end].TrimEnd('.');
                if (name.Length > "PhotoViewer.".Length)
                    RecordType(sourceType, name, reason, depth: 0);

                index = Math.Max(end, index + 1);
            }
        }

        private static bool IsTypeNameCharacter(char value) =>
            char.IsLetterOrDigit(value) || value is '.' or '+' or '_' or '`';

        private void RecordType(string sourceType, string targetType, string reason, int depth, string? targetNamespace = null)
        {
            if (targetType.Length == 0)
                throw new InvalidOperationException($"类型名为空（源类型 {sourceType}，引用种类 {reason}）。");

            var targetNs = targetNamespace ?? NamespaceOfTypeName(targetType);
            if (!IsPhotoViewerNamespace(targetNs)) return;

            var sourceNs = NamespaceOfTypeName(sourceType);
            if (sourceNs.Length == 0 || sourceNs == targetNs) return;
            _edges.Add(new TypeEdge(sourceNs, sourceType, targetNs, targetType, reason));
        }

        private string TypeReferenceFullName(TypeReferenceHandle handle)
        {
            var reference = _reader.GetTypeReference(handle);
            var name = _reader.GetString(reference.Name);
            return reference.ResolutionScope.Kind == HandleKind.TypeReference
                ? TypeReferenceFullName((TypeReferenceHandle)reference.ResolutionScope) + "+" + name
                : name;
        }

        private string TypeReferenceNamespace(TypeReferenceHandle handle)
        {
            var reference = _reader.GetTypeReference(handle);
            return reference.ResolutionScope.Kind == HandleKind.TypeReference
                ? TypeReferenceNamespace((TypeReferenceHandle)reference.ResolutionScope)
                : _reader.GetString(reference.Namespace);
        }

        private string NamespaceOf(TypeDefinitionHandle handle)
        {
            var definition = _reader.GetTypeDefinition(handle);
            var declaring = definition.GetDeclaringType();
            return declaring.IsNil ? _reader.GetString(definition.Namespace) : NamespaceOf(declaring);
        }

        public string DescribeType(TypeDefinitionHandle handle) => FullTypeName(handle);

        public string DescribeTypeReference(TypeReferenceHandle handle)
        {
            var ns = TypeReferenceNamespace(handle);
            var name = TypeReferenceFullName(handle);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private string FullTypeName(TypeDefinitionHandle handle)
        {
            var definition = _reader.GetTypeDefinition(handle);
            var own = _reader.GetString(definition.Name);
            var declaring = definition.GetDeclaringType();
            if (!declaring.IsNil) return FullTypeName(declaring) + "+" + own;

            var ns = _reader.GetString(definition.Namespace);
            return ns.Length == 0 ? own : ns + "." + own;
        }

        private string OuterTypeName(TypeDefinitionHandle handle)
        {
            var definition = _reader.GetTypeDefinition(handle);
            var declaring = definition.GetDeclaringType();
            if (!declaring.IsNil) return OuterTypeName(declaring);

            var ns = _reader.GetString(definition.Namespace);
            var name = _reader.GetString(definition.Name);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private static string NamespaceOfTypeName(string typeName)
        {
            int separator = typeName.LastIndexOf('.');
            return separator < 0 ? string.Empty : typeName[..separator];
        }

        private static bool IsPhotoViewerNamespace(string ns) =>
            ns.StartsWith("PhotoViewer", StringComparison.Ordinal);
    }

    /// <summary>把签名中的每个类型句柄转成类型边；泛型实参、数组元素、指针与 byref 逐层展开。</summary>
    private sealed class SignatureCollector : ISignatureTypeProvider<bool, object?>
    {
        private readonly MetadataScanner _scanner;
        private readonly string _sourceType;
        private readonly string _reason;

        public SignatureCollector(MetadataScanner scanner, string sourceType, string reason)
        {
            _scanner = scanner;
            _sourceType = sourceType;
            _reason = reason;
        }

        public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, _reason);
            return true;
        }

        public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, _reason);
            return true;
        }

        public bool GetTypeFromSpecification(
            MetadataReader reader,
            object? genericContext,
            TypeSpecificationHandle handle,
            byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, _reason);
            return true;
        }

        public bool GetArrayType(bool elementType, ArrayShape shape) => elementType;
        public bool GetByReferenceType(bool elementType) => elementType;
        public bool GetFunctionPointerType(MethodSignature<bool> signature) => false;
        public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments) => genericType || typeArguments.Any(static argument => argument);
        public bool GetGenericMethodParameter(object? genericContext, int index) => false;
        public bool GetGenericTypeParameter(object? genericContext, int index) => false;
        public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => unmodifiedType;
        public bool GetPinnedType(bool elementType) => elementType;
        public bool GetPointerType(bool elementType) => elementType;
        public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => false;
        public bool GetSZArrayType(bool elementType) => elementType;
    }

    /// <summary>
    /// 自定义特性解码使用的类型载体：保留类型全名，供 <see cref="ICustomAttributeTypeProvider{TType}"/>
    /// 正确识别 <c>System.Type</c> 参数与枚举底层宽度；解码失败直接抛出并交由最外层门禁报告。
    /// </summary>
    private sealed record AttributeType(string? FullName, bool IsComposite = false);

    /// <summary>自定义特性的构造器与 <c>typeof</c> 实参同样折算为类型边。</summary>
    private sealed class AttributeCollector : ICustomAttributeTypeProvider<AttributeType>
    {
        private static readonly AttributeType SystemType = new("System.Type");

        private readonly MetadataScanner _scanner;
        private readonly string _sourceType;

        public AttributeCollector(MetadataScanner scanner, string sourceType)
        {
            _scanner = scanner;
            _sourceType = sourceType;
        }

        public AttributeType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, "自定义特性参数");
            return new AttributeType(_scanner.DescribeType(handle));
        }

        public AttributeType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, "自定义特性参数");
            return new AttributeType(_scanner.DescribeTypeReference(handle));
        }

        public AttributeType GetTypeFromSpecification(
            MetadataReader reader,
            AttributeType genericContext,
            TypeSpecificationHandle handle,
            byte rawTypeKind)
        {
            _scanner.Record(_sourceType, handle, "自定义特性参数");
            return new AttributeType(null);
        }

        public AttributeType GetPrimitiveType(PrimitiveTypeCode typeCode) => new(null);

        public AttributeType GetSystemType() => SystemType;

        public bool IsSystemType(AttributeType type) => !type.IsComposite && type.FullName == SystemType.FullName;

        public AttributeType GetTypeFromSerializedName(string name)
        {
            _scanner.RecordNamedType(_sourceType, name, "自定义特性参数");
            return new AttributeType(name);
        }

        public PrimitiveTypeCode GetUnderlyingEnumType(AttributeType type)
        {
            var resolved = type.FullName is { } name ? Type.GetType(name, throwOnError: false) : null;
            // 同一程序集内的枚举不会被 Type.GetType（只按 mscorlib/调用方程序集解析）命中，回退到被扫描程序集查找。
            resolved ??= type.FullName is { } scannedName
                ? typeof(PhotoViewer.Core.Design.StringCatalog).Assembly.GetType(scannedName, throwOnError: false)
                : null;
            if (resolved is not { IsEnum: true })
                throw new InvalidOperationException($"无法解析自定义特性枚举类型 {type.FullName ?? "（未知）"} 的底层类型。");

            return Type.GetTypeCode(Enum.GetUnderlyingType(resolved)) switch
            {
                TypeCode.Byte => PrimitiveTypeCode.Byte,
                TypeCode.SByte => PrimitiveTypeCode.SByte,
                TypeCode.Int16 => PrimitiveTypeCode.Int16,
                TypeCode.UInt16 => PrimitiveTypeCode.UInt16,
                TypeCode.Int32 => PrimitiveTypeCode.Int32,
                TypeCode.UInt32 => PrimitiveTypeCode.UInt32,
                TypeCode.Int64 => PrimitiveTypeCode.Int64,
                TypeCode.UInt64 => PrimitiveTypeCode.UInt64,
                var code => throw new InvalidOperationException(
                    $"自定义特性枚举类型 {type.FullName} 的底层类型 {code} 不受支持。"),
            };
        }

        public AttributeType GetArrayType(AttributeType elementType, ArrayShape shape) => elementType with { IsComposite = true };
        public AttributeType GetByReferenceType(AttributeType elementType) => elementType with { IsComposite = true };
        public AttributeType GetFunctionPointerType(MethodSignature<AttributeType> signature) => new(null);
        public AttributeType GetGenericInstantiation(AttributeType genericType, ImmutableArray<AttributeType> typeArguments) => genericType;
        public AttributeType GetGenericMethodParameter(AttributeType genericContext, int index) => new(null);
        public AttributeType GetGenericTypeParameter(AttributeType genericContext, int index) => new(null);
        public AttributeType GetModifiedType(AttributeType modifier, AttributeType unmodifiedType, bool isRequired) => unmodifiedType;
        public AttributeType GetPinnedType(AttributeType elementType) => elementType with { IsComposite = true };
        public AttributeType GetPointerType(AttributeType elementType) => elementType with { IsComposite = true };
        public AttributeType GetSZArrayType(AttributeType elementType) => elementType with { IsComposite = true };
    }

    // ---- 校验 ----

    private sealed record NamespaceAllowance(string SourceNamespace, string TargetNamespace, string Reason);

    private sealed record TypePairAllowance(string SourceType, string TargetType, string Reason);

    private sealed class ValidationReport
    {
        public List<string> UnregisteredNamespaces { get; } = [];
        public List<string> RootTypeViolations { get; } = [];
        public List<string> ReverseDependencies { get; } = [];
        public List<string> CycleDependencies { get; } = [];
        public List<string> StaleAllowances { get; } = [];
        public int UsedNamespaceAllowances { get; set; }
        public int UsedTypePairAllowances { get; set; }
    }

    private static ValidationReport Validate(
        ScanResult scan,
        IReadOnlyList<NamespaceRule> registry,
        IReadOnlyList<string> rootCoreAllowance,
        IReadOnlyList<string> rootTypeAllowance,
        IReadOnlyList<NamespaceAllowance> namespaceAllowances,
        IReadOnlyList<TypePairAllowance> typePairAllowances)
    {
        var report = new ValidationReport();
        var allNamespaces = new SortedSet<string>(scan.Namespaces, StringComparer.Ordinal);
        foreach (var edge in scan.Edges)
        {
            allNamespaces.Add(edge.SourceNamespace);
            allNamespaces.Add(edge.TargetNamespace);
        }

        var layers = ResolveLayers(allNamespaces, registry, report.UnregisteredNamespaces);

        ValidateRootTypes(scan, "PhotoViewer.Core", rootCoreAllowance, report);
        ValidateRootTypes(scan, "PhotoViewer", rootTypeAllowance, report);

        var usedNamespaceAllowances = new HashSet<NamespaceAllowance>();
        var usedTypePairAllowances = new HashSet<TypePairAllowance>();
        var sameLevelEdges = new HashSet<(string Source, string Target)>();

        foreach (var edge in scan.Edges.OrderBy(static edge => edge.SourceType, StringComparer.Ordinal)
                     .ThenBy(static edge => edge.TargetType, StringComparer.Ordinal))
        {
            if (!layers.TryGetValue(edge.SourceNamespace, out var sourceLayer)
                || !layers.TryGetValue(edge.TargetNamespace, out var targetLayer))
                continue;

            if (sourceLayer < targetLayer)
            {
                if (!TryAllow(edge, namespaceAllowances, typePairAllowances, usedNamespaceAllowances, usedTypePairAllowances))
                    report.ReverseDependencies.Add(Describe(edge, $"逆向 B{(int)sourceLayer}→B{(int)targetLayer}"));
            }
            else if (sourceLayer == targetLayer)
            {
                sameLevelEdges.Add((edge.SourceNamespace, edge.TargetNamespace));
            }
        }

        var cyclePairs = FindCycleEdges(sameLevelEdges).ToHashSet();
        foreach (var edge in scan.Edges
                     .Where(candidate => cyclePairs.Contains((candidate.SourceNamespace, candidate.TargetNamespace)))
                     .OrderBy(static candidate => candidate.SourceType, StringComparer.Ordinal)
                     .ThenBy(static candidate => candidate.TargetType, StringComparer.Ordinal))
        {
            if (!TryAllow(edge, namespaceAllowances, typePairAllowances, usedNamespaceAllowances, usedTypePairAllowances))
                report.CycleDependencies.Add(Describe(edge, $"同层 B{(int)layers[edge.SourceNamespace]} 成环"));
        }

        foreach (var allowance in namespaceAllowances)
            if (!usedNamespaceAllowances.Contains(allowance))
                report.StaleAllowances.Add($"命名空间对 {allowance.SourceNamespace} → {allowance.TargetNamespace}：{allowance.Reason}");

        foreach (var allowance in typePairAllowances)
            if (!usedTypePairAllowances.Contains(allowance))
                report.StaleAllowances.Add($"类型对 {allowance.SourceType} → {allowance.TargetType}：{allowance.Reason}");

        report.UsedNamespaceAllowances = usedNamespaceAllowances.Count;
        report.UsedTypePairAllowances = usedTypePairAllowances.Count;
        return report;
    }

    private static Dictionary<string, Layer> ResolveLayers(
        IEnumerable<string> namespaces,
        IReadOnlyList<NamespaceRule> registry,
        List<string> unregistered)
    {
        var layers = new Dictionary<string, Layer>(StringComparer.Ordinal);
        foreach (var ns in namespaces)
        {
            NamespaceRule? match = null;
            foreach (var rule in registry.OrderByDescending(static rule => rule.Namespace.Length))
            {
                if (ns == rule.Namespace
                    || (rule.IncludesSubnamespaces && ns.StartsWith(rule.Namespace + ".", StringComparison.Ordinal)))
                {
                    match = rule;
                    break;
                }
            }

            if (match is null)
            {
                unregistered.Add($"{ns}（未在 00-architecture.md §1 登记层级）");
                continue;
            }

            layers[ns] = match.Layer;
        }

        return layers;
    }

    private static void ValidateRootTypes(
        ScanResult scan,
        string rootNamespace,
        IReadOnlyList<string> allowance,
        ValidationReport report)
    {
        var actual = rootNamespace == "PhotoViewer.Core" ? scan.RootCoreTypes : scan.RootTypes;
        var allowed = allowance.ToHashSet(StringComparer.Ordinal);

        foreach (var type in actual)
            if (!allowed.Contains(type))
                report.RootTypeViolations.Add($"{type}（根命名空间 {rootNamespace} 出现未登记类型）");

        foreach (var type in allowed)
            if (!actual.Contains(type))
                report.RootTypeViolations.Add($"{type}（白名单类型已不存在，应删除该棘轮条目）");
    }

    private static bool TryAllow(
        TypeEdge edge,
        IReadOnlyList<NamespaceAllowance> namespaceAllowances,
        IReadOnlyList<TypePairAllowance> typePairAllowances,
        HashSet<NamespaceAllowance> usedNamespaceAllowances,
        HashSet<TypePairAllowance> usedTypePairAllowances)
    {
        // 根命名空间与非根命名空间都先匹配精确类型对：命名空间级白名单不得放行其它类型。
        foreach (var allowance in typePairAllowances)
        {
            if (allowance.SourceType != edge.SourceType || allowance.TargetType != edge.TargetType) continue;
            usedTypePairAllowances.Add(allowance);
            return true;
        }

        if (IsRootNamespace(edge.SourceNamespace) || IsRootNamespace(edge.TargetNamespace))
            return false;

        foreach (var allowance in namespaceAllowances)
        {
            if (allowance.SourceNamespace != edge.SourceNamespace
                || allowance.TargetNamespace != edge.TargetNamespace) continue;
            usedNamespaceAllowances.Add(allowance);
            return true;
        }

        return false;
    }

    private static bool IsRootNamespace(string ns) =>
        ns is "PhotoViewer.Core" or "PhotoViewer";

    private static string Describe(TypeEdge edge, string kind) =>
        $"{edge.SourceType} → {edge.TargetType}（{kind}，{edge.SourceNamespace} → {edge.TargetNamespace}，引用位置：{edge.Reason}）";

    /// <summary>Tarjan 求同层命名空间强连通分量，返回分量内全部有向边。</summary>
    private static List<(string Source, string Target)> FindCycleEdges(HashSet<(string Source, string Target)> edges)
    {
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (source, target) in edges)
        {
            if (!adjacency.TryGetValue(source, out var targets))
                adjacency[source] = targets = [];
            if (!targets.Contains(target)) targets.Add(target);
            if (!adjacency.ContainsKey(target)) adjacency[target] = [];
        }

        var indexByNode = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<HashSet<string>>();
        int nextIndex = 0;

        void StrongConnect(string node)
        {
            indexByNode[node] = nextIndex;
            lowLink[node] = nextIndex;
            nextIndex++;
            stack.Push(node);
            onStack.Add(node);

            foreach (var target in adjacency[node])
            {
                if (!indexByNode.ContainsKey(target))
                {
                    StrongConnect(target);
                    lowLink[node] = Math.Min(lowLink[node], lowLink[target]);
                }
                else if (onStack.Contains(target))
                {
                    lowLink[node] = Math.Min(lowLink[node], indexByNode[target]);
                }
            }

            if (lowLink[node] != indexByNode[node]) return;

            var component = new HashSet<string>(StringComparer.Ordinal);
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            } while (member != node);

            if (component.Count > 1) components.Add(component);
        }

        foreach (var node in adjacency.Keys)
            if (!indexByNode.ContainsKey(node))
                StrongConnect(node);

        return edges
            .Where(edge => components.Any(component =>
                component.Contains(edge.Source) && component.Contains(edge.Target)))
            .OrderBy(static edge => edge.Source, StringComparer.Ordinal)
            .ThenBy(static edge => edge.Target, StringComparer.Ordinal)
            .ToList();
    }

    // ---- 负向自测 ----

    /// <summary>
    /// 用合成扫描结果走真实校验路径：未登记命名空间、未登记逆向依赖、陈旧白名单都必须失败，
    /// 同层无环与已登记逆向依赖的基线必须通过。
    /// </summary>
    private static void RunNegativeSelfTests(Checks c)
    {
        c.Section("ARCH-01 校验器负向自测");

        var clean = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Memory", "PhotoViewer.Core.Image"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapLoader",
                "PhotoViewer.Core.Memory", "PhotoViewer.Core.Memory.DecodePriority", "方法签名")]);

        var cleanReport = Validate(clean, NamespaceRegistry, [], [], [], []);
        SelfTest(c, "正向基线：已登记低层依赖不报错",
            cleanReport.UnregisteredNamespaces.Count == 0
            && cleanReport.ReverseDependencies.Count == 0
            && cleanReport.CycleDependencies.Count == 0
            && cleanReport.StaleAllowances.Count == 0,
            DescribeReport(cleanReport));

        var layerIssues = new List<string>();
        var layerMap = ResolveLayers(
            ["PhotoViewer.Core.Imaging.Pixels", "PhotoViewer.Core.Storage.IO"],
            NamespaceRegistry,
            layerIssues);
        SelfTest(c, "命名空间归属：未登记的二级命名空间继承父层级，显式登记的二级命名空间覆盖父层级",
            layerIssues.Count == 0
            && layerMap.TryGetValue("PhotoViewer.Core.Imaging.Pixels", out var inheritedLayer)
            && inheritedLayer == Layer.B0
            && layerMap.TryGetValue("PhotoViewer.Core.Storage.IO", out var registeredLayer)
            && registeredLayer == Layer.B1,
            $"Core.Imaging.Pixels（未登记，父级 B0）={(layerMap.TryGetValue("PhotoViewer.Core.Imaging.Pixels", out var inheritedResolved) ? inheritedResolved : "未登记")}，"
            + $"Core.Storage.IO（显式登记 B1，父级 B0）={(layerMap.TryGetValue("PhotoViewer.Core.Storage.IO", out var registeredResolved) ? registeredResolved : "未登记")}");

        var unregistered = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.MysteryModule"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.MysteryModule", "PhotoViewer.Core.MysteryModule.MysteryType",
                "PhotoViewer.Core.MysteryModule", "PhotoViewer.Core.MysteryModule.MysteryType", "字段")]);
        var unregisteredReport = Validate(unregistered, NamespaceRegistry, [], [], [], []);
        SelfTest(c, "负向：未登记命名空间明确失败",
            unregisteredReport.UnregisteredNamespaces.Count == 1
            && unregisteredReport.UnregisteredNamespaces[0].Contains("PhotoViewer.Core.MysteryModule", StringComparison.Ordinal),
            DescribeReport(unregisteredReport));

        var reverse = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Memory", "PhotoViewer.Core.Image"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Memory", "PhotoViewer.Core.Memory.MemoryGovernor",
                "PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapLoader", "IL 引用")]);
        var reverseReport = Validate(reverse, NamespaceRegistry, [], [], [], []);
        SelfTest(c, "负向：新逆向依赖明确失败并报源类型→目标类型",
            reverseReport.ReverseDependencies.Count == 1
            && reverseReport.ReverseDependencies[0].Contains("PhotoViewer.Core.Memory.MemoryGovernor", StringComparison.Ordinal)
            && reverseReport.ReverseDependencies[0].Contains("→ PhotoViewer.Core.Image.BitmapLoader", StringComparison.Ordinal)
            && reverseReport.ReverseDependencies[0].Contains("逆向 B1→B2", StringComparison.Ordinal),
            DescribeReport(reverseReport));

        var cycle = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Image", "PhotoViewer.Core.AI"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [
                new TypeEdge("PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapPrefetcher",
                    "PhotoViewer.Core.AI", "PhotoViewer.Core.AI.AnalysisResultCache", "IL 引用"),
                new TypeEdge("PhotoViewer.Core.AI", "PhotoViewer.Core.AI.AnalysisResultCache",
                    "PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapLoader", "IL 引用"),
            ]);
        var cycleReport = Validate(cycle, NamespaceRegistry, [], [], [], []);
        SelfTest(c, "负向：新的同层成环明确失败",
            cycleReport.CycleDependencies.Count == 2
            && cycleReport.CycleDependencies.All(detail => detail.Contains("同层 B2 成环", StringComparison.Ordinal)),
            DescribeReport(cycleReport));

        var allowedReverse = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Memory", "PhotoViewer.Core.Image"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Memory", "PhotoViewer.Core.Memory.MemoryGovernor",
                "PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapLoader", "IL 引用")]);
        var allowedReport = Validate(
            allowedReverse,
            NamespaceRegistry,
            [],
            [],
            [new NamespaceAllowance("PhotoViewer.Core.Memory", "PhotoViewer.Core.Image", "自测登记")],
            []);
        SelfTest(c, "正向基线：已登记逆向依赖不报错",
            allowedReport.ReverseDependencies.Count == 0 && allowedReport.StaleAllowances.Count == 0,
            DescribeReport(allowedReport));

        var exactPair = new TypePairAllowance(
            "PhotoViewer.Core.Exif.ExifLoader",
            "PhotoViewer.Core.Library.ImageFile",
            "自测精确类型对");
        var exactAllowed = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Exif", "PhotoViewer.Core.Library"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Exif", "PhotoViewer.Core.Exif.ExifLoader",
                "PhotoViewer.Core.Library", "PhotoViewer.Core.Library.ImageFile", "字段")]);
        var exactReport = Validate(
            exactAllowed,
            NamespaceRegistry,
            [],
            [],
            [],
            [exactPair]);
        SelfTest(c, "正向：非根逆向边按精确类型对放行",
            exactReport.ReverseDependencies.Count == 0
            && exactReport.StaleAllowances.Count == 0
            && exactReport.UsedTypePairAllowances == 1,
            DescribeReport(exactReport));

        var exactEscape = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Exif", "PhotoViewer.Core.Library"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Exif", "PhotoViewer.Core.Exif.SessionMetadataCache",
                "PhotoViewer.Core.Library", "PhotoViewer.Core.Library.ImageFile", "字段")]);
        var exactEscapeReport = Validate(
            exactEscape,
            NamespaceRegistry,
            [],
            [],
            [],
            [exactPair]);
        SelfTest(c, "负向：同命名空间的其它类型不能借用精确类型对白名单",
            exactEscapeReport.ReverseDependencies.Count == 1
            && exactEscapeReport.ReverseDependencies[0].Contains(
                "PhotoViewer.Core.Exif.SessionMetadataCache", StringComparison.Ordinal)
            && exactEscapeReport.StaleAllowances.Count == 1,
            DescribeReport(exactEscapeReport));

        var stale = new ScanResult(
            new SortedSet<string>(["PhotoViewer.Core.Memory", "PhotoViewer.Core.Image"], StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            new SortedSet<string>(StringComparer.Ordinal),
            [new TypeEdge("PhotoViewer.Core.Image", "PhotoViewer.Core.Image.BitmapLoader",
                "PhotoViewer.Core.Memory", "PhotoViewer.Core.Memory.DecodePriority", "方法签名")]);
        var staleReport = Validate(
            stale,
            NamespaceRegistry,
            [],
            [],
            [new NamespaceAllowance("PhotoViewer.Core.Memory", "PhotoViewer.Core.Image", "自测陈旧")],
            []);
        SelfTest(c, "负向：已不存在的旧白名单条目明确失败",
            staleReport.StaleAllowances.Count == 1
            && staleReport.StaleAllowances[0].Contains("PhotoViewer.Core.Memory → PhotoViewer.Core.Image", StringComparison.Ordinal),
            DescribeReport(staleReport));
    }

    private static void SelfTest(Checks c, string item, bool passed, string evidence)
    {
        if (passed)
        {
            c.Pass(item);
            Console.WriteLine("       证据：" + evidence);
        }
        else
        {
            c.Fail(item, evidence);
        }
    }

    private static string DescribeReport(ValidationReport report)
    {
        var parts = new List<string>();
        if (report.UnregisteredNamespaces.Count > 0) parts.Add("未登记：" + string.Join("；", report.UnregisteredNamespaces));
        if (report.RootTypeViolations.Count > 0) parts.Add("根类型：" + string.Join("；", report.RootTypeViolations));
        if (report.ReverseDependencies.Count > 0) parts.Add("逆向：" + string.Join("；", report.ReverseDependencies));
        if (report.CycleDependencies.Count > 0) parts.Add("成环：" + string.Join("；", report.CycleDependencies));
        if (report.StaleAllowances.Count > 0) parts.Add("陈旧：" + string.Join("；", report.StaleAllowances));
        return parts.Count == 0 ? "无违规" : string.Join(" | ", parts);
    }
}
