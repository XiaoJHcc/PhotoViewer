using AppKit;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Main;

namespace PhotoViewer.Mac.Native;

public sealed partial class MacMainWindow
{
    /// <summary>重建系统应用菜单与照片右键菜单（启动与语言切换共用，避免残留旧菜单项引用）。</summary>
    private void RebuildMenus()
    {
        _menuChecks.Clear();
        _menuAvailability.Clear();
        BuildMenus();
        _root.Menu = ContextMenu();
        Photo.Menu = _root.Menu;
        UpdateMenuChecks();
    }

    /// <summary>系统应用菜单，所有查看操作共享与按钮相同的执行入口。</summary>
    private void BuildMenus()
    {
        var menu = CreateMenu();
        var app = CreateMenu(MacProductInfo.DisplayName);
        app.AddItem(Item(Strings.Menu.Settings, AppleSymbolNames.Menu.Settings, ShowSettings, ","));
        app.AddItem(NSMenuItem.SeparatorItem);
        app.AddItem(Item(Strings.Menu.MacQuit(MacProductInfo.DisplayName), AppleSymbolNames.Menu.Quit, () => NSApplication.SharedApplication.Terminate(null), "q"));
        menu.AddItem(new NSMenuItem(MacProductInfo.DisplayName) { Submenu = app });
        var file = CreateMenu(Strings.Menu.MacFile);
        file.AddItem(Item(Strings.Menu.OpenFile, AppleSymbolNames.Menu.OpenFile, () => _ = OpenPickerAsync(false)));
        file.AddItem(Item(Strings.Menu.OpenFolder, AppleSymbolNames.Menu.OpenFolder, () => _ = OpenPickerAsync(true)));
        menu.AddItem(new NSMenuItem(Strings.Menu.MacFile) { Submenu = file });
        var view = CreateMenu(Strings.Menu.MacView);
        int displayGroup = -1;
        foreach (var entry in PhotoMenuCatalog.Build(MenuState, includeOpenFile: false))
        {
            if (entry.Group is not (PhotoMenuCatalog.PaneGroup or PhotoMenuCatalog.PreviewGroup)) continue;
            if (entry.Group != displayGroup)
            {
                if (displayGroup >= 0) view.AddItem(NSMenuItem.SeparatorItem);
                displayGroup = entry.Group;
            }
            AddCheck(view, entry.Text, () => IsMenuChecked(entry.Id), () => ExecuteMenu(entry.Id),
                () => IsMenuEnabled(entry.Id), MenuSymbol(entry.Id));
        }
        menu.AddItem(new NSMenuItem(Strings.Menu.MacView) { Submenu = view });
        var tools = CreateMenu(Strings.Menu.MacTools);
        var exif = Item(Strings.Menu.MacExifDetails, AppleSymbolNames.Menu.Tools, () => ShowTools(0));
        tools.AddItem(exif);
        _menuAvailability.Add((exif, () => _main.Tools.IsExifDetailEnabled));
        tools.AddItem(Item($"{MacProductInfo.DiagnosticName}…", AppleSymbolNames.Menu.Analysis, () => ShowTools(1)));
        menu.AddItem(new NSMenuItem(Strings.Menu.MacTools) { Submenu = tools });
        _actionsMenu = CreateMenu(Strings.Menu.MacActions);
        menu.AddItem(new NSMenuItem(Strings.Menu.MacActions) { Submenu = _actionsMenu });
        RebuildActionMenu();
        NSApplication.SharedApplication.MainMenu = menu;
        UpdateMenuChecks();
    }
    /// <summary>AppKit 自动启用会在打开菜单时覆盖业务禁用态；统一关闭，并在每次打开前同步。</summary>
    private NSMenu CreateMenu(string title = "")
    {
        var menu = new NSMenu(title) { AutoEnablesItems = false };
        _menuDelegate ??= new MenuDelegate(this);
        menu.Delegate = _menuDelegate;
        return menu;
    }

    private sealed class MenuDelegate(MacMainWindow owner) : NSMenuDelegate
    {
        public override void MenuWillOpen(NSMenu menu) => owner.UpdateMenuChecks();
    }

    /// <summary>操作菜单始终列出完整设置命令，控制栏显隐只影响按钮。</summary>
    private void RebuildActionMenu()
    {
        if (_actionsMenu == null) return;
        _menuAvailability.RemoveAll(entry => ReferenceEquals(entry.Item.Menu, _actionsMenu));
        _actionsMenu.RemoveAllItems();
        foreach (var hotkey in _main.Settings.Hotkeys)
        {
            string command = hotkey.Command;
            var item = Item(hotkey.Name, AppleSymbolNames.ForCommand(command), () => Execute(command));
            _actionsMenu.AddItem(item);
            _menuAvailability.Add((item, () => command == "Open" || _main.CurrentFile != null));
        }
        UpdateMenuChecks();
    }
    /// <summary>原生菜单项勾选与可用性复用同一业务属性（MENU-07：无照片时雾天增强置灰）。</summary>
    /// <param name="menu">目标菜单。</param>
    /// <param name="title">菜单项文案。</param>
    /// <param name="isChecked">勾选态来源。</param>
    /// <param name="action">执行入口。</param>
    /// <param name="isEnabled">可用性来源；null 表示始终可用。</param>
    /// <param name="symbol">SF Symbols 名称；null 表示不显示图标。</param>
    private void AddCheck(NSMenu menu, string title, Func<bool> isChecked, Action action, Func<bool>? isEnabled = null, string? symbol = null)
    {
        var item = Item(title, symbol, action); menu.AddItem(item); _menuChecks.Add((item, isChecked, isEnabled));
    }
    /// <summary>同步菜单当前勾选与可用性，避免按钮、菜单与布局状态分叉。</summary>
    private void UpdateMenuChecks()
    {
        foreach (var check in _menuChecks)
        {
            check.Item.State = check.Checked() ? NSCellStateValue.On : NSCellStateValue.Off;
            check.Item.Enabled = check.Enabled?.Invoke() ?? true;
        }
        foreach (var entry in _menuAvailability) entry.Item.Enabled = entry.Enabled();
    }
    private static NSMenuItem Item(string title, string? symbol, Action action, string? shortcut = null)
    {
        var item = shortcut == null
            ? new NSMenuItem(title, (_, _) => action())
            : new NSMenuItem(title, shortcut, (_, _) => action());
        if (symbol != null) item.Image = MacSymbols.Get(symbol);
        return item;
    }
    /// <summary>照片原生右键菜单，顺序与设计一致：打开、栏位显隐、雾天增强、工具、设置。</summary>
    private NSMenu ContextMenu()
    {
        var menu = CreateMenu();
        int group = -1;
        foreach (var entry in PhotoMenuCatalog.Build(MenuState, includeOpenFile: true))
        {
            if (entry.Group != group)
            {
                if (group >= 0) menu.AddItem(NSMenuItem.SeparatorItem);
                group = entry.Group;
            }
            if (entry.IsCheck)
                AddCheck(menu, entry.Text, () => IsMenuChecked(entry.Id), () => ExecuteMenu(entry.Id),
                    () => IsMenuEnabled(entry.Id), MenuSymbol(entry.Id));
            else
                menu.AddItem(Item(entry.Text, MenuSymbol(entry.Id), () => ExecuteMenu(entry.Id)));
        }
        UpdateMenuChecks();
        return menu;
    }

    /// <summary>菜单构建时读取的共享状态快照（MENU-02：每次弹出按当前状态重建勾选）。</summary>
    private PhotoMenuState MenuState => new(
        _main.CurrentFile != null, _main.IsThumbnailViewVisible, _main.IsAnalysisViewVisible,
        _main.IsControlViewVisible, Session.IsEnhanced);

    /// <summary>主图菜单项的 SF Symbols（MENU-06：命令项与勾选项都带前置图标）。</summary>
    private static string? MenuSymbol(PhotoMenuItemId id) => id switch
    {
        PhotoMenuItemId.OpenFile => AppleSymbolNames.Menu.OpenFile,
        PhotoMenuItemId.OpenFolder => AppleSymbolNames.Menu.OpenFolder,
        PhotoMenuItemId.Filmstrip => AppleSymbolNames.Menu.Filmstrip,
        PhotoMenuItemId.Analysis => AppleSymbolNames.Menu.Analysis,
        PhotoMenuItemId.ControlBar => AppleSymbolNames.Menu.Control,
        PhotoMenuItemId.Enhance => AppleSymbolNames.Menu.Enhance,
        PhotoMenuItemId.Tools => AppleSymbolNames.Menu.Tools,
        _ => AppleSymbolNames.Menu.Settings,
    };

    /// <summary>菜单项勾选态取共享状态，与按钮和布局共用同一判据。</summary>
    private bool IsMenuChecked(PhotoMenuItemId id) => id switch
    {
        PhotoMenuItemId.Filmstrip => _main.IsThumbnailViewVisible,
        PhotoMenuItemId.Analysis => _main.IsAnalysisViewVisible,
        PhotoMenuItemId.ControlBar => _main.IsControlViewVisible,
        PhotoMenuItemId.Enhance => Session.IsEnhanced,
        _ => false,
    };

    /// <summary>MENU-07：无当前照片时只置灰雾天增强，其余项照常可用。</summary>
    private bool IsMenuEnabled(PhotoMenuItemId id)
        => id != PhotoMenuItemId.Enhance || _main.CurrentFile != null;

    /// <summary>菜单项执行入口与按钮、快捷键共用同一命令/方法。</summary>
    private void ExecuteMenu(PhotoMenuItemId id)
    {
        switch (id)
        {
            case PhotoMenuItemId.OpenFile: _ = OpenPickerAsync(false); break;
            case PhotoMenuItemId.OpenFolder: _ = OpenPickerAsync(true); break;
            case PhotoMenuItemId.Filmstrip: _main.ToggleThumbnailView(); break;
            case PhotoMenuItemId.Analysis: _main.ToggleAnalysisView(); break;
            case PhotoMenuItemId.ControlBar: _main.ToggleControlView(); break;
            case PhotoMenuItemId.Enhance: Execute("ToggleEnhance"); break;
            case PhotoMenuItemId.Tools: ShowTools(); break;
            case PhotoMenuItemId.Settings: ShowSettings(); break;
        }
    }
}
