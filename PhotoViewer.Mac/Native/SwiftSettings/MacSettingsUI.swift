// MacSettingsUI.swift — PhotoViewer 原生设置窗口（SwiftUI / macOS 26）
//
// 该文件由 MSBuild 目标 `_BuildSwiftSettingsDylib` 用 swiftc 编译成
// Contents/MonoBundle/libMacSettingsUI.dylib，供 C# 侧的
// MacNativeSettingsPresenter 通过 C ABI 调用。
//
// 设计：C# 拥有设置工作副本与全部业务/校验/持久化逻辑；本文件只负责
// macOS 26 系统设置外观的 SwiftUI 渲染与真实 AppKit 事件录制。
// 状态以 JSON 快照由 C# 推入；用户交互统一回传 JSON 动作，再由 C#
// 推送新状态刷新界面（单一数据源，避免两侧状态漂移）。

import SwiftUI
import AppKit

// MARK: - 状态模型（与 C# 侧 MacSettingsBridge DTO 一一对应，camelCase）

/// 文件格式条目。
struct SVFormat: Codable {
    var name: String
    var extensions: String
    var enabled: Bool
}

/// EXIF 显示条目。
struct SVExifItem: Codable {
    var name: String
    var enabled: Bool
}

/// 缩放比例预设条目。
struct SVPreset: Codable {
    var id: String
    var index: Int
    var text: String
    var display: String
}

/// 控制栏功能（快捷键）条目。
struct SVHotkey: Codable {
    var name: String
    /// 命令图标（SF Symbols 名，取自 AppleSymbolNames.ForCommand）；空串表示无图标。
    var symbol: String
    var isDisplay: Bool
    var primary: String
    var secondary: String
    var primaryConflict: Bool
    var secondaryConflict: Bool
    /// 空串 / "primary" / "secondary"，用于显示录制态。
    var recording: String
}

/// 布局模式条目。
struct SVLayoutMode: Codable {
    var name: String
    var description: String
}

/// 文件分页状态。
struct SVFileState: Codable {
    var sameNameAsOnePhoto: Bool
    var formats: [SVFormat]
    var nativeParallelism: Int
    var nativeParallelismMax: Int
    var cacheMemory: Int
    var cacheCount: Int
    var preloadForward: Int
    var preloadBackward: Int
    var preloadCenter: Int
    var preloadDelay: Int
    var preloadMax: Int
    /// 数值行的显示文本由 C# 按格式化令牌给出，Swift 不拼单位。
    var nativeParallelismText: String = ""
    var cacheMemoryText: String = ""
    var cacheCountText: String = ""
    var preloadForwardText: String = ""
    var preloadBackwardText: String = ""
    var preloadCenterText: String = ""
    var preloadDelayText: String = ""
    var budgetInfo: String
    var budgetLevel: String
    var cacheCountInfo: String
    var cacheCountLevel: String
    /// 警告文字色（`color.settings.warning` 令牌，0xAARRGGBB；占位状态为 0）。
    var warningColor: UInt32 = 0
}

/// 预览分页状态。
struct SVPreviewState: Codable {
    var showZoomIndicator: Bool
    var presets: [SVPreset]
}

/// 控制分页状态。
struct SVControlState: Codable {
    var layoutModes: [SVLayoutMode]
    var layoutIndex: Int
    var hotkeys: [SVHotkey]
    var useAppleKeyboard: Bool
    var mappingTargets: [String]
    var commandTarget: Int
    var optionTarget: Int
    var controlTarget: Int
    var recordingActive: Bool
}

/// EXIF 分页状态。
struct SVExifState: Codable {
    var items: [SVExifItem]
    var showRating: Bool
    var safeSetRating: Bool
    var enableRatingDatabase: Bool
    var ratingDatabaseWriteModes: [String]
    var ratingDatabaseWriteMode: Int
}

/// AI 分页状态。
struct SVAiState: Codable {
    var dinoEnabled: Bool
    var similarityThreshold: Int
    var maxResults: Int
    var similarityThresholdText: String = ""
    var maxResultsText: String = ""
    var immediateCompute: Bool
    var immediateCvCompute: Bool
    var clearButtonText: String
    var clearStatus: String
    var clearBusy: Bool
}

/// 设置界面文案令牌：全部由 C# 用共享 `Strings` 填充，本文件不持有业务文案。
struct SVSettingsLabels: Codable {
    var windowTitle: String = ""
    var categoryFile: String = ""
    var categoryPreview: String = ""
    var categoryControl: String = ""
    var categoryExif: String = ""
    var categoryAi: String = ""
    var fileSameNameTitle: String = ""
    var fileSameNameSubtitle: String = ""
    var fileFormatsHeader: String = ""
    var fileCacheGroup: String = ""
    var fileDecodeThreads: String = ""
    var fileCacheMemory: String = ""
    var fileCacheCount: String = ""
    var filePreloadForward: String = ""
    var filePreloadBackward: String = ""
    var filePreloadCenter: String = ""
    var filePreloadDelay: String = ""
    var previewZoomIndicator: String = ""
    var previewPresets: String = ""
    var previewAddPreset: String = ""
    var previewRemovePreset: String = ""
    var previewPresetPercentLabel: String = ""
    var previewInvalidPreset: String = ""
    var layoutGroupTitle: String = ""
    var layoutSidebarTitle: String = ""
    var controlCommandsGroup: String = ""
    var controlAppleKeyboardGroup: String = ""
    var controlUseAppleKeyboard: String = ""
    var controlMappingNone: String = ""
    var hotkeyRecording: String = ""
    var hotkeyUnset: String = ""
    var hotkeyRecordHint: String = ""
    var exifGroupTitle: String = ""
    var exifRatingGroup: String = ""
    var exifShowRating: String = ""
    var exifSafeRating: String = ""
    var exifSafeRatingSubtitle: String = ""
    var aiSimilarityGroup: String = ""
    var aiThreshold: String = ""
    var aiMaxResults: String = ""
    var aiDiagnosisGroup: String = ""
    var aiImmediateDino: String = ""
    var aiImmediateCv: String = ""
    var aiDatabaseGroup: String = ""
    var dialogClearDatabaseCardTitle: String = ""
    var dialogClearDatabaseTitle: String = ""
    var dialogClearDatabaseBody: String = ""
    var dialogClearDatabaseConfirm: String = ""
    var dialogCancel: String = ""
    var dialogOk: String = ""

    /// 侧栏分类顺序（SETTINGS-02）。
    var categoryTitles: [String] {
        [categoryFile, categoryPreview, categoryControl, categoryExif, categoryAi]
    }
}

/// 设置窗口完整状态。
struct SVState: Codable {
    var category: Int
    var title: String
    var canGoBack: Bool
    var canGoForward: Bool
    var labels: SVSettingsLabels = SVSettingsLabels()
    var file: SVFileState
    var preview: SVPreviewState
    var control: SVControlState
    var exif: SVExifState
    var ai: SVAiState

    /// 解码失败时的安全占位，避免窗口空白崩溃。
    static var empty: SVState {
        SVState(
            category: 0, title: "", canGoBack: false, canGoForward: false,
            labels: SVSettingsLabels(),
            file: SVFileState(
                sameNameAsOnePhoto: true, formats: [],
                nativeParallelism: 8, nativeParallelismMax: 8,
                cacheMemory: 2048, cacheCount: 30,
                preloadForward: 10, preloadBackward: 5, preloadCenter: 5,
                preloadDelay: 1000, preloadMax: 10,
                budgetInfo: "", budgetLevel: "normal", cacheCountInfo: "", cacheCountLevel: "normal"),
            preview: SVPreviewState(showZoomIndicator: true, presets: []),
            control: SVControlState(
                layoutModes: [], layoutIndex: 2, hotkeys: [], useAppleKeyboard: true,
                mappingTargets: [],
                commandTarget: 1, optionTarget: 2, controlTarget: 1, recordingActive: false),
            exif: SVExifState(
                items: [], showRating: true, safeSetRating: true,
                enableRatingDatabase: false,
                ratingDatabaseWriteModes: [],
                ratingDatabaseWriteMode: 0),
            ai: SVAiState(
                dinoEnabled: false, similarityThreshold: 85, maxResults: 8,
                immediateCompute: false, immediateCvCompute: false,
                clearButtonText: "", clearStatus: "", clearBusy: false))
    }
}

/// 侧栏分类的静态外观（SF Symbol / 系统设置风格底板颜色）；标题取 `labels.categoryTitles`。
struct SVCategory {
    let symbol: String
    let color: Color

    static let all: [SVCategory] = [
        SVCategory(symbol: "folder.fill", color: .blue),
        SVCategory(symbol: "photo.fill", color: .purple),
        SVCategory(symbol: "keyboard.fill", color: .gray),
        SVCategory(symbol: "info.circle.fill", color: .orange),
        SVCategory(symbol: "sparkles", color: .pink),
    ]
}

// MARK: - C ABI 出口（C# 通过 NativeLibrary 调用的导出函数）

/// 全局单例宿主：窗口、桥接模型、回调函数指针与事件监视器。
enum PV {
    /// C# 注册的动作回调；返回值 1 表示消费当前事件（录制时不透传）。
    static var actionHandler: (@convention(c) (UnsafePointer<CChar>?) -> Int32)?
    /// C# 注册的窗口关闭回调。
    static var closeHandler: (@convention(c) () -> Void)?
    /// 当前设置窗口。
    static var window: NSWindow?
    /// 当前桥接模型。
    static var bridge: SettingsBridge?
    /// 本地事件监视器句柄。
    static var monitor: Any?
    /// 窗口关闭代理，持有以防提前释放。
    static var windowDelegate: WindowCloseDelegate?
}

/// 在必要时切到主线程同步执行，保证 AppKit 调用线程正确。
func onMain(_ block: () -> Void) {
    if Thread.isMainThread {
        block()
    } else {
        DispatchQueue.main.sync(execute: block)
    }
}

/// 注册 C# 的动作回调。
@_cdecl("pv_settings_set_action_handler")
public func pv_settings_set_action_handler(_ handler: @escaping @convention(c) (UnsafePointer<CChar>?) -> Int32) {
    PV.actionHandler = handler
}

/// 注册 C# 的窗口关闭回调。
@_cdecl("pv_settings_set_close_handler")
public func pv_settings_set_close_handler(_ handler: @escaping @convention(c) () -> Void) {
    PV.closeHandler = handler
}

/// 创建（或复用）设置窗口并载入初始状态。
@_cdecl("pv_settings_show")
public func pv_settings_show(_ json: UnsafePointer<CChar>?) {
    guard let json else { return }
    let text = String(cString: json)
    onMain {
        ensureWindow()
        PV.bridge?.apply(text)
        PV.window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }
}

/// 用 C# 计算出的最新状态刷新界面。
@_cdecl("pv_settings_update_state")
public func pv_settings_update_state(_ json: UnsafePointer<CChar>?) {
    guard let json else { return }
    let text = String(cString: json)
    onMain { PV.bridge?.apply(text) }
}

/// 关闭设置窗口；会触发关闭回调，由 C# 完成工作副本回写。
@_cdecl("pv_settings_close")
public func pv_settings_close() {
    onMain { PV.window?.close() }
}

/// 读取窗口号，供宿主 screencapture 取证。
@_cdecl("pv_settings_window_number")
public func pv_settings_window_number() -> Int32 {
    var number: Int32 = 0
    onMain { number = Int32(PV.window?.windowNumber ?? 0) }
    return number
}

/// 校验窗口是否为深色外观。
@_cdecl("pv_settings_is_dark")
public func pv_settings_is_dark() -> Int32 {
    var dark = false
    onMain { dark = PV.window?.appearance?.name == .darkAqua }
    return dark ? 1 : 0
}

/// 校验内容控制器是否已挂载 SwiftUI 宿主视图。
@_cdecl("pv_settings_has_hosting_controller")
public func pv_settings_has_hosting_controller() -> Int32 {
    var mounted = false
    onMain { mounted = (PV.window?.contentViewController as? NSHostingController<SettingsRootView>)?.view.superview != nil }
    return mounted ? 1 : 0
}

/// 调整窗口内容尺寸，用于窗口缩放回归。
@_cdecl("pv_settings_set_content_size")
public func pv_settings_set_content_size(_ width: Double, _ height: Double) {
    onMain { PV.window?.setContentSize(NSSize(width: width, height: height)) }
}

/// 进入快捷键录制态（供程序化验收复用）。
@_cdecl("pv_settings_begin_recording")
public func pv_settings_begin_recording(_ hotkeyIndex: Int32, _ primary: Int32) {
    onMain { PV.bridge?.send(["type": "beginRecord", "index": Int(hotkeyIndex), "intValue": primary != 0 ? 1 : 0]) }
}

/// 把设置窗口真实合成画面（优先 screencapture -l 窗口捕获，回退 cacheDisplay）导出为 PNG（验收取证）。
@_cdecl("pv_settings_render")
public func pv_settings_render(_ path: UnsafePointer<CChar>?) {
    guard let path else { return }
    let text = String(cString: path)
    var winNum: Int = 0
    onMain {
        PV.window?.contentView?.layoutSubtreeIfNeeded()
        PV.window?.displayIfNeeded()
        winNum = PV.window?.windowNumber ?? 0
    }
    if winNum > 0 {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        proc.arguments = ["-o", "-x", "-l", "\(winNum)", text]
        try? proc.run()
        proc.waitUntilExit()
        if proc.terminationStatus == 0,
           let attrs = try? FileManager.default.attributesOfItem(atPath: text),
           let size = attrs[.size] as? NSNumber, size.intValue > 2048 {
            return
        }
    }
    onMain {
        guard let view = PV.window?.contentView,
              let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        guard let data = rep.representation(using: .png, properties: [:]) else { return }
        try? data.write(to: URL(fileURLWithPath: text))
    }
}

/// 双栏窗口：固定标题时忽略 SwiftUI navigationTitle 对窗口标题的回写。
final class SidebarWindow: NSWindow {
    var pinnedTitle: String?

    override var title: String {
        get { super.title }
        set { super.title = pinnedTitle ?? newValue }
    }
}

/// 把 C# 推送的标题固定到窗口上，阻止 SwiftUI 用分页标题覆盖窗口标题。
func applyWindowTitle(_ title: String, to window: NSWindow?) {
    guard let window, !title.isEmpty else { return }
    (window as? SidebarWindow)?.pinnedTitle = title
    window.title = title
}

/// 设置与工具窗口共用的双栏窗口外观：统一标题栏、深色外观与工具栏样式。
func makeSidebarWindow(title: String, size: NSSize, minSize: NSSize, content: NSViewController) -> NSWindow {
    let window = SidebarWindow(
        contentRect: NSRect(x: 0, y: 0, width: size.width, height: size.height),
        styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
        backing: .buffered, defer: false)
    window.title = title
    window.titlebarAppearsTransparent = true
    window.appearance = NSAppearance(named: .darkAqua)
    window.contentViewController = content
    window.minSize = minSize
    window.toolbarStyle = .unified
    window.isReleasedWhenClosed = false
    window.center()
    return window
}

/// 创建窗口、SwiftUI 宿主控制器与本地事件监视器。
private func ensureWindow() {
    if PV.window != nil { return }
    let bridge = SettingsBridge()
    PV.bridge = bridge
    let hosting = NSHostingController(rootView: SettingsRootView(vm: bridge))
    let window = makeSidebarWindow(title: "", size: NSSize(width: 880, height: 720), minSize: NSSize(width: 760, height: 540), content: hosting)
    let delegate = WindowCloseDelegate()
    PV.windowDelegate = delegate
    window.delegate = delegate
    PV.window = window
    installMonitor()
}

/// 安装全局本地事件监视器：录制态时捕获真实按键/鼠标/滚轮事件并交由 C# 判定。
private func installMonitor() {
    guard PV.monitor == nil else { return }
    let mask: NSEvent.EventTypeMask = [.keyDown, .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel]
    PV.monitor = NSEvent.addLocalMonitorForEvents(matching: mask) { event in
        guard let bridge = PV.bridge else { return event }
        if let eventWindow = event.window, eventWindow !== PV.window { return event }
        if bridge.state.control.recordingActive { return bridge.capture(event) ? nil : event }
        if event.type == .leftMouseDown, !bridge.presetDrafts.isEmpty {
            if let editor = PV.window?.firstResponder as? NSTextView,
               let field = editor.delegate as? NSTextField {
                let point = field.convert(event.locationInWindow, from: nil)
                if !field.bounds.contains(point) { bridge.commitPresets() }
            } else { bridge.commitPresets() }
        }
        return event
    }
}

/// 窗口关闭代理：清理宿主并通知 C# 完成回写。
final class WindowCloseDelegate: NSObject, NSWindowDelegate {
    func windowWillClose(_ notification: Notification) {
        PV.bridge?.commitPresets()
        if PV.bridge?.presetError == true {
            let alert = NSAlert()
            alert.messageText = PV.bridge?.state.labels.previewInvalidPreset ?? ""
            alert.runModal()
            PV.bridge?.presetError = false
        }
        PV.window = nil
        PV.bridge = nil
        PV.closeHandler?()
    }
}

// MARK: - 桥接模型

/// 面向 SwiftUI 的可观察桥接：持有 C# 推送的状态，并把交互回传为 JSON 动作。
final class SettingsBridge: ObservableObject {
    @Published var state: SVState = .empty
    @Published var selectedCategory: Int? = 0
    @Published var presetDrafts: [String: String] = [:]
    @Published var presetError = false

    func commitPreset(_ id: String) {
        guard let draft = presetDrafts.removeValue(forKey: id) else { return }
        guard let value = Double(draft.trimmingCharacters(in: .whitespacesAndNewlines)),
              value.isFinite, value > 0, value <= 1600 else {
            presetError = true
            return
        }
        send(["type": "applyPreset", "presetId": id, "text": draft])
    }

    func commitPresets() {
        for id in Array(presetDrafts.keys) { commitPreset(id) }
    }

    /// 应用 C# 推送的完整状态；控件自带的草稿在此复位为权威值。
    func apply(_ json: String) {
        guard let data = json.data(using: .utf8) else { return }
        do {
            let decoded = try JSONDecoder().decode(SVState.self, from: data)
            state = decoded
            selectedCategory = decoded.category
            let ids = Set(decoded.preview.presets.map(\.id))
            presetDrafts = presetDrafts.filter { ids.contains($0.key) }
            applyWindowTitle(decoded.labels.windowTitle, to: PV.window)
        } catch {
            FileHandle.standardError.write(Data("[MacSettingsUI] state decode failed: \(error)\n".utf8))
        }
    }

    /// 把动作序列化后交给 C# 处理；返回 C# 的消费标记（录制用）。
    @discardableResult
    func send(_ action: [String: Any]) -> Int32 {
        if action["type"] as? String != "applyPreset" { commitPresets() }
        guard let data = try? JSONSerialization.data(withJSONObject: action),
              let json = String(data: data, encoding: .utf8) else { return 0 }
        return sendRaw(json)
    }

    /// 侧栏选择变化：本地即时更新并回传分类动作。
    func requestCategory(_ index: Int?) {
        selectedCategory = index
        guard let index, index != state.category else { return }
        send(["type": "selectCategory", "index": index])
    }

    /// 录制态捕获真实事件：按事件类型只读取相关字段（无关字段在合成事件上会抛异常），
    /// 序列化后回传 C#，由 C# 复用共享手势映射判定。
    func capture(_ event: NSEvent) -> Bool {
        let type = event.type.rawValue
        let modifiers = event.modifierFlags.rawValue
        var keyCode = 0
        var buttonNumber = 0
        var deltaY = 0.0
        var precise = false
        var characters = ""
        switch event.type {
        case .keyDown:
            keyCode = Int(event.keyCode)
            characters = Self.escapeJSON(String((event.charactersIgnoringModifiers ?? "").prefix(4)))
        case .leftMouseDown, .rightMouseDown, .otherMouseDown:
            buttonNumber = event.buttonNumber
        case .scrollWheel:
            let delta = event.scrollingDeltaY
            deltaY = delta.isFinite ? Double(delta) : 0
            precise = event.hasPreciseScrollingDeltas
        default:
            return false
        }
        let json = "{"
            + "\"type\":\"recordEvent\","
            + "\"eventType\":\(type),"
            + "\"keyCode\":\(keyCode),"
            + "\"modifiers\":\(modifiers),"
            + "\"buttonNumber\":\(buttonNumber),"
            + "\"scrollingDeltaY\":\(deltaY),"
            + "\"precise\":\(precise),"
            + "\"characters\":\"\(characters)\""
            + "}"
        return sendRaw(json) == 1
    }

    /// 直接把 JSON 字符串交给 C# 处理。
    func sendRaw(_ json: String) -> Int32 {
        guard let handler = PV.actionHandler else { return 0 }
        return json.withCString { handler($0) }
    }

    /// 转义 JSON 字符串字面量中的控制字符与引号。
    private static func escapeJSON(_ text: String) -> String {
        var output = ""
        for scalar in text.unicodeScalars {
            switch scalar {
            case "\"": output += "\\\""
            case "\\": output += "\\\\"
            case "\n": output += "\\n"
            case "\r": output += "\\r"
            case "\t": output += "\\t"
            default:
                if scalar.value < 0x20 { output += String(format: "\\u%04x", scalar.value) }
                else { output.unicodeScalars.append(scalar) }
            }
        }
        return output
    }

    // MARK: 绑定工厂

    /// 布尔绑定：写入即回传 setBool 动作。
    func bindBool(_ key: String, _ get: @escaping () -> Bool) -> Binding<Bool> {
        Binding(get: get, set: { [weak self] value in
            self?.send(["type": "setBool", "key": key, "boolValue": value])
        })
    }

    /// 整数绑定：写入即回传 setInt 动作。
    func bindInt(_ key: String, _ get: @escaping () -> Int) -> Binding<Int> {
        Binding(get: get, set: { [weak self] value in
            self?.send(["type": "setInt", "key": key, "intValue": value])
        })
    }

    /// 整数绑定（Double 形态，供 Slider 使用）。
    func bindIntAsDouble(_ key: String, _ get: @escaping () -> Int) -> Binding<Double> {
        Binding(
            get: { Double(get()) },
            set: { [weak self] value in
                self?.send(["type": "setInt", "key": key, "intValue": Int(value.rounded())])
            })
    }
}

// MARK: - 根视图

/// 设置窗口根视图：macOS 26 原生 NavigationSplitView 双栏结构。
/// 侧栏用系统 `List(selection:)` 承载选中态，由 macOS 绘制标准侧栏高亮
/// （自动跟随系统强调色、圆角与左右留白），不再手绘背景色与行内边距。
struct SettingsRootView: View {
    @ObservedObject var vm: SettingsBridge

    var body: some View {
        NavigationSplitView(columnVisibility: .constant(.all)) {
            List(selection: selection) {
                ForEach(Array(SVCategory.all.enumerated()), id: \.offset) { index, category in
                    Label {
                        Text(vm.state.labels.categoryTitles[index])
                    } icon: {
                        CategoryIcon(symbol: category.symbol, color: category.color)
                    }
                    .tag(index)
                }
            }
            .listStyle(.sidebar)
            .navigationSplitViewColumnWidth(min: 200, ideal: 210, max: 220)
            .toolbar(removing: .sidebarToggle)
        } detail: {
            SettingsDetailView(vm: vm)
        }
        .preferredColorScheme(.dark)
        .frame(minWidth: 760, minHeight: 540)
        .alert(vm.state.labels.previewInvalidPreset, isPresented: $vm.presetError) {
            Button(vm.state.labels.dialogOk, role: .cancel) {}
        }
    }

    /// 侧栏选中绑定：用户点选回传分类动作；C# 推送的分类变更经 getter 反映到侧栏。
    /// 忽略清空选择（设置侧栏始终有当前分类），避免出现无高亮的空态。
    private var selection: Binding<Int?> {
        Binding(
            get: { vm.selectedCategory ?? vm.state.category },
            set: { newValue in
                guard let newValue else { return }
                vm.requestCategory(newValue)
            })
    }
}

/// 侧栏分类图标：系统设置风格的彩色圆角图标底板（渐变随强调色保持层次）。
/// 设置与工具窗口共用同一底板尺寸与圆角。
struct CategoryIcon: View {
    let symbol: String
    let color: Color

    var body: some View {
        Image(systemName: symbol)
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(.white)
            .frame(width: 22, height: 22)
            .background(color.gradient, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
    }
}

/// 右侧详情：按分类切换到对应分页，并挂载历史前进/后退与分页标题。
struct SettingsDetailView: View {
    @ObservedObject var vm: SettingsBridge

    var body: some View {
        VStack(spacing: 0) {
            Group {
                switch vm.state.category {
                case 0: FileSettingsPage(vm: vm)
                case 1: PreviewSettingsPage(vm: vm)
                case 2: ControlSettingsPage(vm: vm)
                case 3: ExifSettingsPage(vm: vm)
                default: AiSettingsPage(vm: vm)
                }
            }
        }
        .navigationTitle(vm.state.title)
        .toolbar {
            ToolbarItem(placement: .navigation) {
                ControlGroup {
                    Button {
                        vm.send(["type": "navigate", "forward": false])
                    } label: {
                        Image(systemName: "chevron.left")
                    }
                    .disabled(!vm.state.canGoBack)
                    .help("后退")

                    Button {
                        vm.send(["type": "navigate", "forward": true])
                    } label: {
                        Image(systemName: "chevron.right")
                    }
                    .disabled(!vm.state.canGoForward)
                    .help("前进")
                }
                .controlGroupStyle(.navigation)
            }
        }
    }
}

// MARK: - 通用行与工具

/// 设置界面统一的尺寸规范：对齐 macOS 系统设置分组表单的行高与留白。
/// 内嵌可排序列表的行高与边距全部取自此处，避免各分页各行其是导致单行高度不一致。
enum SettingsMetrics {
    /// 单行内容（勾选框 / 文字 / 把手）的行高。
    static let rowHeight: CGFloat = 38
    /// 含副标题两行内容时的行高。
    static let rowHeightTall: CGFloat = 54
    /// 行内容距卡片边缘的水平留白。
    static let rowHorizontalInset: CGFloat = 8
    /// 行内容在行内的上下留白。
    static let rowVerticalInset: CGFloat = 4

    /// 行内容可用高度（行高扣除上下留白）。
    static func contentHeight(_ rowHeight: CGFloat) -> CGFloat { rowHeight - rowVerticalInset * 2 }
}

/// 内嵌可排序列表的统一行：固定行高、统一四周留白、透明行背景。
private struct SettingsListRowModifier: ViewModifier {
    let height: CGFloat

    func body(content: Content) -> some View {
        content
            .frame(height: SettingsMetrics.contentHeight(height))
            .listRowInsets(EdgeInsets(top: SettingsMetrics.rowVerticalInset,
                                      leading: SettingsMetrics.rowHorizontalInset,
                                      bottom: SettingsMetrics.rowVerticalInset,
                                      trailing: SettingsMetrics.rowHorizontalInset))
            .listRowBackground(Color.clear)
    }
}

/// 内嵌可排序列表的统一容器：固定行高、不自带滚动，交由外层 Form 滚动。
private struct SettingsReorderListModifier: ViewModifier {
    let rows: Int
    let rowHeight: CGFloat

    func body(content: Content) -> some View {
        content
            .listStyle(.plain)
            .environment(\.defaultMinListRowHeight, rowHeight)
            .scrollDisabled(true)
            .scrollContentBackground(.hidden)
            .frame(height: CGFloat(max(1, rows)) * rowHeight)
    }
}

extension View {
    /// 按统一规范设置内嵌列表行的行高与留白。
    func settingsListRow(_ height: CGFloat) -> some View { modifier(SettingsListRowModifier(height: height)) }
    /// 按统一规范设置内嵌可排序列表容器。
    func settingsReorderList(rows: Int, rowHeight: CGFloat) -> some View {
        modifier(SettingsReorderListModifier(rows: rows, rowHeight: rowHeight))
    }
}

/// 把语义级别映射到 SwiftUI 颜色；警告色取 C# 推来的设计令牌（0xAARRGGBB，不在此硬编码色值）。
func levelColor(_ level: String, _ warningColor: UInt32) -> Color {
    switch level {
    case "warning":
        return Color(
            .sRGB,
            red: Double((warningColor >> 16) & 0xFF) / 255,
            green: Double((warningColor >> 8) & 0xFF) / 255,
            blue: Double(warningColor & 0xFF) / 255,
            opacity: Double((warningColor >> 24) & 0xFF) / 255)
    case "error": return .red
    default: return .secondary
    }
}

/// 拖拽把手图标。
struct DragHandle: View {
    var body: some View {
        Image(systemName: "line.3.horizontal")
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(.tertiary)
            .padding(.horizontal, 4)
            .padding(.vertical, 4)
    }
}

/// 一行可勾选并带拖拽把手的列表项内容。
struct CheckableRow<Trailing: View>: View {
    let enabled: Binding<Bool>
    let title: String
    let subtitle: String?
    @ViewBuilder let trailing: () -> Trailing

    init(enabled: Binding<Bool>, title: String, subtitle: String? = nil, @ViewBuilder trailing: @escaping () -> Trailing) {
        self.enabled = enabled
        self.title = title
        self.subtitle = subtitle
        self.trailing = trailing
    }

    var body: some View {
        HStack(spacing: 8) {
            Toggle("", isOn: enabled)
                .toggleStyle(.checkbox)
                .labelsHidden()
            VStack(alignment: .leading, spacing: 1) {
                Text(title)
                if let subtitle, !subtitle.isEmpty {
                    Text(subtitle).font(.caption).foregroundStyle(.secondary)
                }
            }
            Spacer(minLength: 8)
            trailing()
            DragHandle()
        }
    }
}

/// 将 SwiftUI List.onMove 的插入偏移（移除前坐标）转换为 C# Move(fromIndex, toIndex) 的目标索引（移除后坐标）。
func convertMoveOffset(from offsets: IndexSet, to destination: Int) -> (from: Int, to: Int)? {
    guard let from = offsets.first else { return nil }
    let to = destination > from ? destination - 1 : destination
    guard from != to else { return nil }
    return (from, to)
}

/// 等宽数值文本。
struct ValueText: View {
    let text: String
    var body: some View {
        Text(text).monospacedDigit().foregroundStyle(.secondary)
    }
}

// MARK: - 文件分页

/// 文件分页：同名合并、支持格式勾选排序、缓存与预加载。
struct FileSettingsPage: View {
    @ObservedObject var vm: SettingsBridge
    private var file: SVFileState { vm.state.file }
    private var labels: SVSettingsLabels { vm.state.labels }

    var body: some View {
        Form {
            Section {
                Toggle(isOn: vm.bindBool("file.sameName") { vm.state.file.sameNameAsOnePhoto }) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(labels.fileSameNameTitle)
                        Text(labels.fileSameNameSubtitle)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
                .toggleStyle(.switch)
            }

            Section(labels.fileFormatsHeader) {
                List {
                    ForEach(Array(file.formats.enumerated()), id: \.element.name) { index, format in
                        CheckableRow(
                            enabled: vm.bindBool("file.format.\(index)") { vm.state.file.formats[index].enabled },
                            title: format.name,
                            subtitle: format.extensions
                        ) { EmptyView() }
                        .settingsListRow(SettingsMetrics.rowHeightTall)
                    }
                    .onMove { offsets, destination in
                        if let move = convertMoveOffset(from: offsets, to: destination) {
                            vm.send(["type": "moveFormat", "from": move.from, "to": move.to])
                        }
                    }
                }
                .settingsReorderList(rows: file.formats.count, rowHeight: SettingsMetrics.rowHeightTall)
            }

            Section {
                Stepper(value: vm.bindInt("file.nativeParallelism") { vm.state.file.nativeParallelism },
                        in: 1...max(1, file.nativeParallelismMax)) {
                    HStack {
                        Text(labels.fileDecodeThreads)
                        Spacer()
                        ValueText(text: file.nativeParallelismText)
                    }
                }
                SliderRow(
                    title: labels.fileCacheMemory,
                    value: vm.bindIntAsDouble("file.cacheMemory") { vm.state.file.cacheMemory },
                    range: 512...32768,
                    valueText: file.cacheMemoryText)
                SliderRow(
                    title: labels.fileCacheCount,
                    value: vm.bindIntAsDouble("file.cacheCount") { vm.state.file.cacheCount },
                    range: 1...400,
                    valueText: file.cacheCountText)
                Stepper(value: vm.bindInt("file.preloadForward") { vm.state.file.preloadForward },
                        in: 0...max(0, file.preloadMax)) {
                    HStack {
                        Text(labels.filePreloadForward)
                        Spacer()
                        ValueText(text: file.preloadForwardText)
                    }
                }
                Stepper(value: vm.bindInt("file.preloadBackward") { vm.state.file.preloadBackward },
                        in: 0...max(0, file.preloadMax)) {
                    HStack {
                        Text(labels.filePreloadBackward)
                        Spacer()
                        ValueText(text: file.preloadBackwardText)
                    }
                }
                Stepper(value: vm.bindInt("file.preloadCenter") { vm.state.file.preloadCenter },
                        in: 0...max(0, file.preloadMax)) {
                    HStack {
                        Text(labels.filePreloadCenter)
                        Spacer()
                        ValueText(text: file.preloadCenterText)
                    }
                }
                SliderRow(
                    title: labels.filePreloadDelay,
                    value: vm.bindIntAsDouble("file.preloadDelay") { vm.state.file.preloadDelay },
                    range: 100...2000,
                    valueText: file.preloadDelayText,
                    step: 100)
            } header: {
                Text(labels.fileCacheGroup)
            } footer: {
                VStack(alignment: .leading, spacing: 4) {
                    Text(file.budgetInfo).foregroundStyle(levelColor(file.budgetLevel, file.warningColor))
                    Text(file.cacheCountInfo).foregroundStyle(levelColor(file.cacheCountLevel, file.warningColor))
                }
                .font(.callout)
                .fixedSize(horizontal: false, vertical: true)
            }
        }
        .formStyle(.grouped)
    }
}

/// 拉条行的最小宽度口径：行宽不足时压缩标题而不是压掉拉条与当前值。
private enum SliderRowMetrics {
    /// 拉条最小宽度。
    static let sliderMinWidth: CGFloat = 96
    /// 当前值最小宽度（等宽数字右对齐）。
    static let valueMinWidth: CGFloat = 56
}

/// 拉条行：标题 → 弹性拉条 → 固定最小宽右对齐数值，三者同行（SETTINGS-16）。
/// 行宽不足时先压缩标题（尾部截断），拉条保有自己的最小宽度，不把拉条单独换到下一行。
/// `step` 非空时拉条只落在从 `range` 下界起算的整数倍刻度上，拖动中的中间值不会离开刻度。
struct SliderRow: View {
    let title: String
    let value: Binding<Double>
    let range: ClosedRange<Double>
    let valueText: String
    var step: Double? = nil

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            Text(title)
                .lineLimit(1)
                .truncationMode(.tail)
                .layoutPriority(1)
            Group {
                if let step {
                    Slider(value: value, in: range, step: step)
                } else {
                    Slider(value: value, in: range)
                }
            }
            .tint(.blue)
            .frame(minWidth: SliderRowMetrics.sliderMinWidth)
            ValueText(text: valueText)
                .frame(minWidth: SliderRowMetrics.valueMinWidth, alignment: .trailing)
                .layoutPriority(1)
        }
        .padding(.vertical, 2)
    }
}

// MARK: - 预览分页

/// 预览分页：缩放指示器与缩放比例预设增删编辑。
struct PreviewSettingsPage: View {
    @ObservedObject var vm: SettingsBridge
    private var preview: SVPreviewState { vm.state.preview }
    private var labels: SVSettingsLabels { vm.state.labels }

    var body: some View {
        Form {
            Section {
                Toggle(labels.previewZoomIndicator, isOn: vm.bindBool("preview.showZoom") { vm.state.preview.showZoomIndicator })
                    .toggleStyle(.switch)
            }
            Section(labels.previewPresets) {
                ForEach(preview.presets, id: \.id) { preset in
                    ZStack {
                        HStack(spacing: 6) {
                            PresetField(vm: vm, preset: preset).frame(width: 90, height: 24)
                            Text("%").foregroundStyle(.secondary)
                        }
                        HStack {
                            Spacer()
                            Button { vm.send(["type": "removePreset", "presetId": preset.id]) } label: {
                                Image(systemName: "minus.circle.fill")
                                    .symbolRenderingMode(.palette)
                                    .foregroundStyle(.white, .red)
                                    .font(.system(size: 17))
                            }
                            .buttonStyle(.borderless)
                            .disabled(preview.presets.count <= 1)
                            .help(labels.previewRemovePreset).accessibilityLabel(labels.previewRemovePreset)
                        }
                    }
                }
                HStack {
                    Spacer()
                    Button { vm.send(["type": "addPreset"]) } label: {
                        Image(systemName: "plus.circle.fill").symbolRenderingMode(.palette)
                            .foregroundStyle(.white, .green).font(.system(size: 17))
                    }
                    .buttonStyle(.borderless).help(labels.previewAddPreset).accessibilityLabel(labels.previewAddPreset)
                }
            }
        }
        .formStyle(.grouped)
        .onDisappear { vm.commitPresets() }
    }
}

struct PresetField: NSViewRepresentable {
    @ObservedObject var vm: SettingsBridge
    let preset: SVPreset

    func makeCoordinator() -> Coordinator { Coordinator(vm: vm, id: preset.id) }
    func makeNSView(context: Context) -> NSTextField {
        let field = NSTextField()
        field.identifier = NSUserInterfaceItemIdentifier("preset-" + preset.id)
        field.alignment = .center
        field.isBezeled = true
        field.bezelStyle = .roundedBezel
        field.font = .systemFont(ofSize: 13)
        field.delegate = context.coordinator
        field.target = context.coordinator
        field.action = #selector(Coordinator.submit(_:))
        field.setAccessibilityLabel(vm.state.labels.previewPresetPercentLabel)
        return field
    }
    func updateNSView(_ field: NSTextField, context: Context) {
        let text = vm.presetDrafts[preset.id] ?? preset.text
        if field.stringValue != text { field.stringValue = text }
        if let editor = field.currentEditor(), editor.string != text { editor.string = text }
    }
    final class Coordinator: NSObject, NSTextFieldDelegate {
        let vm: SettingsBridge
        let id: String
        init(vm: SettingsBridge, id: String) { self.vm = vm; self.id = id }
        func controlTextDidChange(_ notification: Notification) {
            guard let field = notification.object as? NSTextField else { return }
            vm.presetDrafts[id] = field.stringValue
        }
        func controlTextDidEndEditing(_ notification: Notification) { vm.commitPreset(id) }
        @objc func submit(_ sender: NSTextField) { vm.commitPreset(id) }
    }
}

// MARK: - 控制分页

/// 控制分页：布局、控制栏功能/快捷键（含真实录制）、苹果键盘映射。
struct ControlSettingsPage: View {
    @ObservedObject var vm: SettingsBridge
    private var control: SVControlState { vm.state.control }
    private var labels: SVSettingsLabels { vm.state.labels }

    var body: some View {
        Form {
            Section {
                Picker(labels.layoutGroupTitle, selection: vm.bindInt("control.layout") { vm.state.control.layoutIndex }) {
                    ForEach(Array(control.layoutModes.enumerated()), id: \.offset) { index, mode in
                        Text(mode.name).tag(index)
                    }
                }
            } header: {
                Text(labels.layoutSidebarTitle)
            } footer: {
                if control.layoutIndex >= 0, control.layoutIndex < control.layoutModes.count {
                    Text(control.layoutModes[control.layoutIndex].description).font(.callout).foregroundStyle(.secondary)
                }
            }

            Section(labels.controlCommandsGroup) {
                List {
                    ForEach(Array(control.hotkeys.enumerated()), id: \.element.name) { index, hotkey in
                        HotkeyRow(
                            vm: vm,
                            index: index,
                            hotkey: hotkey,
                            isEnabled: vm.bindBool("control.hotkey.display.\(index)") { vm.state.control.hotkeys[index].isDisplay })
                        .settingsListRow(SettingsMetrics.rowHeight)
                    }
                    .onMove { offsets, destination in
                        if let move = convertMoveOffset(from: offsets, to: destination) {
                            vm.send(["type": "moveHotkey", "from": move.from, "to": move.to])
                        }
                    }
                }
                .settingsReorderList(rows: control.hotkeys.count, rowHeight: SettingsMetrics.rowHeight)
            }

            Section(labels.controlAppleKeyboardGroup) {
                Toggle(labels.controlUseAppleKeyboard, isOn: vm.bindBool("control.useAppleKeyboard") { vm.state.control.useAppleKeyboard })
                    .toggleStyle(.switch)
                if control.useAppleKeyboard {
                    MappingPicker(vm: vm, title: "⌘ Command", key: "control.mapCommand", selected: control.commandTarget, targets: control.mappingTargets)
                    MappingPicker(vm: vm, title: "⌥ Option", key: "control.mapOption", selected: control.optionTarget, targets: control.mappingTargets)
                    MappingPicker(vm: vm, title: "⌃ Control", key: "control.mapControl", selected: control.controlTarget, targets: control.mappingTargets)
                }
            }
        }
        .formStyle(.grouped)
    }
}

/// 单行快捷键：勾选、命令图标、名称、主/次录制按钮、拖拽把手。
struct HotkeyRow: View {
    @ObservedObject var vm: SettingsBridge
    let index: Int
    let hotkey: SVHotkey
    let isEnabled: Binding<Bool>
    private var labels: SVSettingsLabels { vm.state.labels }

    var body: some View {
        HStack(spacing: 8) {
            Toggle("", isOn: isEnabled).toggleStyle(.checkbox).labelsHidden()
            if !hotkey.symbol.isEmpty {
                Image(systemName: hotkey.symbol)
                    .font(.system(size: 13, weight: .medium))
                    .foregroundStyle(.secondary)
                    .frame(width: 18, height: 18)
                    .accessibilityHidden(true)
            }
            Text(hotkey.name)
            Spacer(minLength: 8)
            RecordButton(
                text: hotkey.primary,
                conflict: hotkey.primaryConflict,
                recording: hotkey.recording == "primary",
                recordingText: labels.hotkeyRecording,
                unsetText: labels.hotkeyUnset,
                tooltip: labels.hotkeyRecordHint
            ) {
                vm.send(["type": "beginRecord", "index": index, "intValue": 1])
            }
            RecordButton(
                text: hotkey.secondary,
                conflict: hotkey.secondaryConflict,
                recording: hotkey.recording == "secondary",
                recordingText: labels.hotkeyRecording,
                unsetText: labels.hotkeyUnset,
                tooltip: labels.hotkeyRecordHint
            ) {
                vm.send(["type": "beginRecord", "index": index, "intValue": 0])
            }
            DragHandle()
        }
    }
}

/// 快捷键录制按钮：显示当前手势文本、录制态或冲突橙色高亮。
struct RecordButton: View {
    let text: String
    let conflict: Bool
    let recording: Bool
    let recordingText: String
    let unsetText: String
    let tooltip: String
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Text(recording ? recordingText : (text.isEmpty ? unsetText : text))
                .font(.system(size: 11))
                .lineLimit(1)
                .frame(width: 108)
                .padding(.vertical, 3)
                .padding(.horizontal, 6)
                .background(RoundedRectangle(cornerRadius: 5).fill(Color(nsColor: .controlBackgroundColor)))
                .overlay(RoundedRectangle(cornerRadius: 5)
                    .stroke(conflict ? Color.orange : Color(nsColor: .separatorColor), lineWidth: 1))
                .foregroundStyle(conflict ? Color.orange : Color.primary)
        }
        .buttonStyle(.plain)
        .help(tooltip)
    }
}

/// 苹果键盘映射下拉行。
struct MappingPicker: View {
    @ObservedObject var vm: SettingsBridge
    let title: String
    let key: String
    let selected: Int
    let targets: [String]

    var body: some View {
        Picker(title, selection: vm.bindInt(key) { selectedForBinding }) {
            ForEach(Array(targets.enumerated()), id: \.offset) { index, target in
                Text(target).tag(index)
            }
        }
    }

    /// 读取当前动作对应字段的最新值，避免闭包捕获过期快照。
    private var selectedForBinding: Int {
        switch key {
        case "control.mapCommand": return vm.state.control.commandTarget
        case "control.mapOption": return vm.state.control.optionTarget
        default: return vm.state.control.controlTarget
        }
    }
}

// MARK: - EXIF 分页

/// EXIF 分页：显示项勾选排序、星级显示与安全写回。
struct ExifSettingsPage: View {
    @ObservedObject var vm: SettingsBridge
    private var exif: SVExifState { vm.state.exif }
    private var labels: SVSettingsLabels { vm.state.labels }

    var body: some View {
        Form {
            Section(labels.exifGroupTitle) {
                List {
                    ForEach(Array(exif.items.enumerated()), id: \.element.name) { index, item in
                        CheckableRow(
                            enabled: vm.bindBool("exif.item.\(index)") { vm.state.exif.items[index].enabled },
                            title: item.name
                        ) { EmptyView() }
                        .settingsListRow(SettingsMetrics.rowHeight)
                    }
                    .onMove { offsets, destination in
                        if let move = convertMoveOffset(from: offsets, to: destination) {
                            vm.send(["type": "moveExif", "from": move.from, "to": move.to])
                        }
                    }
                }
                .settingsReorderList(rows: exif.items.count, rowHeight: SettingsMetrics.rowHeight)
            }
            Section(labels.exifRatingGroup) {
                Toggle(labels.exifShowRating, isOn: vm.bindBool("exif.showRating") { vm.state.exif.showRating })
                    .toggleStyle(.switch)
                Toggle(isOn: vm.bindBool("exif.safeSetRating") { vm.state.exif.safeSetRating }) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(labels.exifSafeRating)
                        Text(labels.exifSafeRatingSubtitle)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
                .toggleStyle(.switch)
            }
        }
        .formStyle(.grouped)
    }
}

// MARK: - AI 分页

/// AI 分页：相似聚类阈值/数量、分析诊断与特征数据库清理。
struct AiSettingsPage: View {
    @ObservedObject var vm: SettingsBridge
    private var ai: SVAiState { vm.state.ai }
    private var labels: SVSettingsLabels { vm.state.labels }
    @State private var confirmingClear = false

    var body: some View {
        Form {
            if ai.dinoEnabled {
                Section(labels.aiSimilarityGroup) {
                    SliderRow(
                        title: labels.aiThreshold,
                        value: vm.bindIntAsDouble("ai.threshold") { vm.state.ai.similarityThreshold },
                        range: 75...95,
                        valueText: ai.similarityThresholdText)
                    SliderRow(
                        title: labels.aiMaxResults,
                        value: vm.bindIntAsDouble("ai.maxResults") { vm.state.ai.maxResults },
                        range: 1...32,
                        valueText: ai.maxResultsText)
                }
            }
            Section(labels.aiDiagnosisGroup) {
                if ai.dinoEnabled {
                    Toggle(labels.aiImmediateDino, isOn: vm.bindBool("ai.immediateCompute") { vm.state.ai.immediateCompute })
                        .toggleStyle(.switch)
                }
                Toggle(labels.aiImmediateCv, isOn: vm.bindBool("ai.immediateCvCompute") { vm.state.ai.immediateCvCompute })
                    .toggleStyle(.switch)
            }
            if ai.dinoEnabled {
                Section(labels.aiDatabaseGroup) {
                    HStack {
                        Text(labels.dialogClearDatabaseCardTitle)
                        Spacer()
                        Button(ai.clearButtonText) { confirmingClear = true }
                            .disabled(ai.clearBusy)
                    }
                    if !ai.clearStatus.isEmpty {
                        Text(ai.clearStatus).font(.callout).foregroundStyle(.secondary)
                    }
                }
            }
        }
        .formStyle(.grouped)
        .confirmationDialog(labels.dialogClearDatabaseTitle, isPresented: $confirmingClear) {
            Button(labels.dialogClearDatabaseConfirm, role: .destructive) { vm.send(["type": "clearDatabase"]) }
            Button(labels.dialogCancel, role: .cancel) {}
        } message: {
            Text(labels.dialogClearDatabaseBody)
        }
    }
}
