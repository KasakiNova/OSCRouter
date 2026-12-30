using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI.ViewManagement;

namespace OscRouter;

public sealed partial class MainWindow : Window
{
    readonly Router router;
    readonly string file;
    readonly DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly UISettings preferences = new();
    readonly List<PathRow> rows = [];
    MenuFlyout? pathMenu;
    PortItem[] ports = [];
    int? displayedPort;
    Settings Config => router.Settings;
    Input? SelectedInput => (Inputs.SelectedItem as PortItem)?.Input;
    PathRow? Selected => Paths.SelectedItem as PathRow;
    Rule? SelectedRule => (Rules.SelectedItem as RuleItem)?.Rule;
    OverlappedPresenter Presenter => (OverlappedPresenter)AppWindow.Presenter;
    internal TrayIcon Tray { get; }
    internal bool IsClosed { get; private set; }
    internal Brush Accent => TargetAddress.Foreground;
    internal Brush Muted => Activity.Foreground;
    internal Brush Warning => PortWarning.Foreground;
    long received, lastPacket;
    int refreshQueued;
    bool reloading;

    internal MainWindow(Router router, string file)
    {
        this.router = router;
        this.file = file;
        InitializeComponent();
        Paths.ContextRequested += ShowPathContextMenu;
        Paths.ContextCanceled += (_, _) => pathMenu?.Hide();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleRegion);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Router.ico"));
        SizeWindow(this, 1150, 720);
        SetMinimum();
        Tray = new TrayIcon(this, RestoreWindow, ExitApplication);
        MainRoot.ActualThemeChanged += (_, _) => UpdateTheme();
        SyncTheme();
        CloseToTray.IsChecked = Config.CloseToTray;
        AppWindow.Closing += MinimizeOnClose;
        Search.TextChanged += (_, _) =>
        {
            Filter(Selected);
            UpdateActions();
            UpdateEmpty();
        };
        Navigation.SelectionChanged += (_, args) =>
        {
            if (Navigation.SelectedIndex == -1 && args.RemovedItems.Count > 0)
                Navigation.SelectedItem = args.RemovedItems[0];
            else Navigate(animate: true);
        };
        Inputs.SelectionChanged += (_, args) =>
        {
            if (reloading) return;
            if (SelectedInput == null && args.RemovedItems.Count > 0)
            {
                Inputs.SelectedItem = args.RemovedItems[0];
                return;
            }
            if (Navigation.SelectedIndex != 0) Navigation.SelectedIndex = 0;
            else Navigate();
        };
        Paths.SelectionChanged += (_, _) => UpdateActions();
        Rules.SelectionChanged += (_, _) => UpdateActions();
        Trusts.SelectionChanged += (_, _) => UpdateActions();
        timer.Tick += (_, _) => RefreshMonitor();
        router.Updated += RequestRefresh;
        MainRoot.Loaded += (_, _) =>
        {
            MainRoot.XamlRoot.Changed += CheckScale;
            Navigation.SelectedIndex = 0;
            if (!Apply(Config, save: false)) Reload(null);
            UpdateTheme();
        };
        VisibilityChanged += (_, _) => UpdateVisibility();
        AppWindow.Changed += (_, args) => { if (args.DidPresenterChange) UpdateVisibility(); };
        Closed += (_, _) =>
        {
            IsClosed = true;
            MainRoot.XamlRoot?.Changed -= CheckScale;
            router.Updated -= RequestRefresh;
            timer.Stop();
            Tray.Dispose();
        };
    }

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint window);

    static double Scale(Window window) => GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0;

    internal static void SizeWindow(Window window, int width, int height)
    {
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Scale(window);
        int w = Math.Min(area.Width, (int)Math.Ceiling(width * scale));
        int h = Math.Min(area.Height, (int)Math.Ceiling(height * scale));
        window.AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    double scale;
    void CheckScale(XamlRoot root, XamlRootChangedEventArgs _)
    {
        if (scale != root.RasterizationScale) SetMinimum();
    }

    void SetMinimum()
    {
        scale = Scale(this);
        Presenter.PreferredMinimumWidth = (int)Math.Ceiling(960 * scale);
        Presenter.PreferredMinimumHeight = (int)Math.Ceiling(650 * scale);
    }

    bool CanRefresh => !IsClosed && AppWindow.IsVisible && Presenter.State != OverlappedPresenterState.Minimized;
    void UpdateVisibility()
    {
        if (!CanRefresh)
        {
            Interlocked.Exchange(ref refreshQueued, 1);
            timer.Stop();
        }
        else if (MainRoot.IsLoaded) RefreshMonitor();
    }

    bool IsDark => MainRoot.ActualTheme == ElementTheme.Dark;
    void SyncTheme()
    {
        FollowSystem.IsChecked = Config.DarkMode == null;
        MainRoot.RequestedTheme = Config.DarkMode switch { true => ElementTheme.Dark, false => ElementTheme.Light, _ => ElementTheme.Default };
        UpdateTheme();
    }

    void UpdateTheme()
{
    ThemeLabel.Text = IsDark ? "切换浅色" : "切换深色";
    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThemeButton, ThemeLabel.Text);
    ThemeIcon.Glyph = IsDark ? "\uE706" : "\uE708";
        var bar = AppWindow.TitleBar;
        bar.ButtonForegroundColor = IsDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        if (MainRoot.IsLoaded) RefreshMonitor();
    }

    void ToggleTheme(object sender, RoutedEventArgs e) => SavePreferences(!IsDark);
    void ChangeFollowMode(object sender, RoutedEventArgs e) => SavePreferences(FollowSystem.IsChecked == true ? null : IsDark);
    void ChangeTrayMode(object sender, RoutedEventArgs e) => SavePreferences(Config.DarkMode);

    async void SavePreferences(bool? dark)
    {
        try { router.UpdatePreferences(dark, CloseToTray.IsChecked == true, file); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CloseToTray.IsChecked = Config.CloseToTray;
            FollowSystem.IsChecked = Config.DarkMode == null;
            if (Config.CloseToTray && !Tray.IsRegistered) ShowTrayNotice(e.Message);
            else await ShowDialog(Dialogs.Message("无法保存偏好设置", e.Message));
            return;
        }
        if (!Config.CloseToTray || Tray.IsRegistered) TrayNotice.Visibility = Visibility.Collapsed;
        else ShowTrayNotice();
        SyncTheme();
    }

    void ShowTrayNotice(string? error = null)
    {
        TrayMessage.Text = error == null ? "托盘不可用。关闭窗口会最小化到任务栏并继续转发。" :
            "托盘不可用。偏好设置保存失败，已恢复原设置。仍可直接退出。";
        ToolTipService.SetToolTip(TrayMessage, error);
        TrayNotice.Visibility = Visibility.Visible;
    }

    void MinimizeOnClose(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (!Config.CloseToTray) return;
        e.Cancel = true;
        if (Tray.IsRegistered)
        {
            TrayNotice.Visibility = Visibility.Collapsed;
            sender.Hide();
        }
        else
        {
            ShowTrayNotice();
            Presenter.Minimize();
        }
    }

    internal void RestoreWindow()
    {
        if (IsClosed) return;
        if (Presenter.State == OverlappedPresenterState.Minimized) Presenter.Restore();
        Activate();
        UpdateVisibility();
    }

    void Exit(object sender, RoutedEventArgs e) => ExitApplication();
    internal void ExitApplication()
    {
        if (IsClosed) return;
        ActiveDialog?.Hide();
        AppWindow.Closing -= MinimizeOnClose;
        Close();
    }

    static Visibility VisibleIf(bool flag) => flag ? Visibility.Visible : Visibility.Collapsed;

    void AnimateEntrance(UIElement element)
    {
        if (!preferences.AnimationsEnabled) return;
        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        var animation = new Storyboard();
        var duration = new Duration(TimeSpan.FromMilliseconds(180));
        var opacity = new DoubleAnimation { From = 0, To = 1, Duration = duration };
        var slide = new DoubleAnimation { From = 8, To = 0, Duration = duration, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(opacity, element);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        Storyboard.SetTarget(slide, offset);
        Storyboard.SetTargetProperty(slide, "Y");
        animation.Children.Add(opacity);
        animation.Children.Add(slide);
        animation.Begin();
    }

    void Navigate(bool animate = false)
    {
        int page = Navigation.SelectedIndex;
        MonitorPage.Visibility = VisibleIf(page == 0);
        RulesPage.Visibility = VisibleIf(page == 1);
        TrustPage.Visibility = VisibleIf(page == 2);
        if (animate) AnimateEntrance(page switch { 1 => RulesPage, 2 => TrustPage, _ => MonitorPage });
        Heading.Text = page switch
        {
            1 => "复制规则", 2 => "可信入口",
            _ => SelectedInput == null ? "实时路径" : $"实时路径   /   {SelectedInput.Port}"
        };
        RefreshMonitor();
        UpdateActions();
    }

    void UpdateActions()
    {
        ScopeButton.IsEnabled = ForwardMain.IsEnabled = SelectedInput != null;
        ForwardMain.IsChecked = SelectedInput?.ForwardToMain == true;
        CopyButton.IsEnabled = Selected != null;
        int trusted = Selected == null ? 0 : Config.Trusted.GetValueOrDefault(Selected.Path);
        TrustButton.IsEnabled = Selected is { CanTrust: true } && SelectedInput != null && trusted != SelectedInput.Port;
        UndoButton.IsEnabled = trusted != 0;
        EditButton.IsEnabled = DeleteButton.IsEnabled = SelectedRule != null;
        RevokeButton.IsEnabled = Trusts.SelectedItem != null;
    }

    void RequestRefresh()
    {
        // Coalesce receiver threads without dispatching one UI operation per datagram.
        if (Volatile.Read(ref refreshQueued) != 0 || Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        // Visibility/state changes take a fresh snapshot and rearm the queue on restore.
        queue.TryEnqueue(() => { if (CanRefresh && !timer.IsEnabled) timer.Start(); });
    }

    internal void RefreshMonitor()
    {
        if (!CanRefresh) return;
        // Arm before taking the snapshot so a packet arriving during refresh isn't lost.
        Interlocked.Exchange(ref refreshQueued, 0);
        long total = Volatile.Read(ref router.Received);
        long now = Environment.TickCount64;
        if (received != total) { received = total; lastPacket = now; }
        bool busy = received > 0 && now - lastPacket < 1000;
        var accent = Accent;
        var muted = Muted;
        var warning = Warning;
        var errors = router.PortErrors;
        var warnings = router.PortWarnings;
        var config = Config;
        bool conflicts = false;
        foreach (var port in ports)
        {
            bool conflict = router.Traffic.HasConflict(port.Port, config.Trusted);
            conflicts |= conflict;
            port.Update(errors.GetValueOrDefault(port.Port), warnings.GetValueOrDefault(port.Port), conflict, warning, muted);
        }
        int activePorts = router.Active;
        long dropped = Volatile.Read(ref router.LoopDrops), omitted = Volatile.Read(ref router.Traffic.NotDisplayed);
        long forwarded = Volatile.Read(ref router.Forwarded), copied = Volatile.Read(ref router.Copied);
        long invalid = Volatile.Read(ref router.Invalid), failures = Volatile.Read(ref router.Errors);
        Activity.Text = activePorts == 0 ? "未监听" : errors.Count != 0 ? "部分监听失败" :
            warnings.Count != 0 ? "部分端口仅 IPv4" : busy ? "正在接收" : "监听中";
        StatusDot.Fill = activePorts == 0 || errors.Count != 0 || warnings.Count != 0 ? warning : busy ? accent : muted;
        Counters.Foreground = failures > 0 || dropped > 0 || errors.Count != 0 || warnings.Count != 0 ? warning : muted;
        Counters.Text = $"监听  {activePorts}/{config.Inputs.Length}    " +
            (dropped > 0 ? $"环路拦截  {dropped:N0}    " : "") +
            $"收包  {total:N0}    OSC 主路已发  {forwarded:N0}    副本  {copied:N0}    无效  {invalid:N0}    错误  {failures:N0}  {router.LastError}" +
            (omitted > 0 ? $"    未显示或已淘汰  {omitted:N0}" : "");
        ToolTipService.SetToolTip(Counters, Counters.Text);
        if (Navigation.SelectedIndex != 0)
        {
            UpdateTimer(busy || conflicts);
            return;
        }

        int? current = SelectedInput?.Port;
        var readings = current is int portNumber ? router.Traffic.Read(portNumber) : [];
        bool reset = displayedPort != current || rows.Count != readings.Length;
        if (displayedPort != current)
        {
            rows.Clear();
            displayedPort = current;
        }
        if (rows.Count > readings.Length) rows.RemoveRange(readings.Length, rows.Count - readings.Length);
        bool warn = false, split = false, separate = false;
        bool filtered = Search.Text.Length != 0;
        var selected = Selected;
        for (int i = 0; i < readings.Length; i++)
        {
            var r = readings[i];
            int trusted = config.Trusted.GetValueOrDefault(r.Path);
            bool active = now - r.LastTick < 1000;
            bool blocked = trusted != 0 && trusted != current;
            busy |= active && !blocked;
            warn |= !blocked && (r.MultipleSenders || (r.Shared && trusted == 0));
            split |= !blocked && r.MultipleSenders;
            separate |= r.MultipleInputs && !r.Shared && !r.MultipleSenders && trusted == 0;
            var (state, brush) = blocked ? ($"已拦截 · 信任 {trusted}", warning) :
                r.MultipleSenders ? ("同入口冲突 · 请拆分", warning) :
                trusted != 0 ? ("可信入口", accent) : r.Shared ? ("多入口冲突", warning) :
                r.MultipleInputs ? ("多来源·目标不同", muted) :
                r.HadConflict ? (active ? "活跃 · 曾冲突" : "空闲 · 曾冲突", muted) :
                active ? ("活跃", accent) : ("空闲", muted);
            if (i == rows.Count) rows.Add(new PathRow());
            var row = rows[i];
            if (row.Path != r.Path)
            {
                if (row == selected)
                {
                    Paths.SelectedIndex = -1;
                    selected = null;
                }
                // Only a filtered view can change membership when an LRU slot is reused.
                reset |= filtered;
            }
            row.Update(r, state, brush);
        }
        if (reset) Filter(selected);
        UpdateTimer(busy || conflicts || warn || separate);
        Notice.Foreground = warn ? warning : muted;
        Notice.Text = $"{readings.Length} 条路径    ·    " +
            (split ? "同一入口的多个来源请先拆分端口。" : warn ? "多个入口发往相同目标，可选择可信入口。" :
                separate ? "多来源未命中共同目标，无需处理。" : "") +
            "信任当前入口后，其他入口转发此路径的主路和所有副本都将被拦截。";
        UpdateActions();
        UpdateEmpty();
    }

    void UpdateTimer(bool needed)
    {
        if (!needed) timer.Stop();
        else if (!timer.IsEnabled) timer.Start();
    }

    void Filter(PathRow? selected)
    {
        string search = Search.Text;
        Paths.ItemsSource = search.Length == 0 ? rows.ToArray() :
            rows.Where(row => row.Path.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected != null && Paths.Items.Contains(selected)) Paths.SelectedItem = selected;
    }

    void UpdateEmpty()
    {
        if (SelectedInput is { } input && router.PortErrors.TryGetValue(input.Port, out var failure))
        {
            Notice.Text = $"端口 {input.Port} 监听失败：{failure}。请检查端口占用后重新监听。";
            Notice.Foreground = Warning;
        }
        PortWarning.Text = SelectedInput is { } port && router.PortWarnings.TryGetValue(port.Port, out var warning)
            ? $"端口 {port.Port} 仅 IPv4 可用：{warning}。请检查 IPv6 端口占用后点击“重新监听”。" : "";
        PortWarning.Visibility = VisibleIf(PortWarning.Text.Length != 0);
        EmptyPaths.Visibility = VisibleIf(Paths.Items.Count == 0);
        if (Paths.Items.Count != 0) return;
        (EmptyTitle.Text, EmptyHint.Text) = SelectedInput == null ? ("未添加入口", "在左侧添加一个 UDP 监听端口。") :
            router.PortErrors.ContainsKey(SelectedInput.Port) || router.Active == 0 ? ("监听未启动", "检查端口占用后，点击重新监听。") :
            Search.Text.Length > 0 ? ("没有匹配的路径", "试试其他关键词或清空搜索。") :
            ("等待 OSC 消息", SelectedInput.Lan ? $"将来源指向本机的局域网 IPv4 地址，UDP 端口 {SelectedInput.Port}。" :
                $"将来源软件的 UDP 目标设置为 127.0.0.1:{SelectedInput.Port}。关闭 OSCQuery 自动发现，改用手动端口。");
    }

    void Reload(int? select, Settings? previousConfig = null)
    {
        if (previousConfig?.Inputs != Config.Inputs || select != null)
        {
            int? port = select ?? SelectedInput?.Port;
            reloading = true;
            Inputs.ItemsSource = ports = Config.Inputs.Select(i => new PortItem(i)).ToArray();
            Inputs.SelectedIndex = Config.Inputs.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(Config.Inputs, i => i.Port == port));
            reloading = false;
        }
        TargetAddress.Text = Config.Main.ToString();
        if (previousConfig?.Copies != Config.Copies)
            Rules.ItemsSource = Config.Copies.Select(r => new RuleItem(r)).ToArray();
        if (previousConfig?.Trusted != Config.Trusted)
            Trusts.ItemsSource = Config.Trusted.Select(entry => new TrustItem(entry.Key, entry.Value)).ToArray();
        EmptyRules.Visibility = VisibleIf(Config.Copies.Length == 0);
        EmptyTrusts.Visibility = VisibleIf(Config.Trusted.Count == 0);
        Navigate();
    }

    bool Apply(Settings settings, int? select = null, bool save = true)
    {
        var previousConfig = Inputs.ItemsSource == null ? null : Config;
        try { router.Apply(settings, save ? file : null); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException
            or System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException)
        {
            if (editorMessage != null) ShowValidation(editorMessage, e.Message);
            else _ = ShowDialog(Dialogs.Message("无法应用设置", e.Message));
            RefreshMonitor();
            return false;
        }
        Reload(select, previousConfig);
        return true;
    }

    void Retry(object sender, RoutedEventArgs e) => Apply(Config, save: false);
    void ClearMonitor(object sender, RoutedEventArgs e)
    {
        router.Traffic.Clear();
        displayedPort = null;
        RefreshMonitor();
    }

    async void ToggleForward(object sender, RoutedEventArgs e)
    {
        if (SelectedInput is not Input input) return;
        if (input is { Port: 9001, ForwardToMain: false } &&
            !await ShowDialog(Dialogs.Message("开启 9001 主路转发？", "9001 通常接收 VRChat 的输出。转回主路可能引发参数回声或循环。", "仍然开启")))
        {
            ForwardMain.IsChecked = false;
            return;
        }
        Apply(Config with { Inputs = Config.Inputs.Select(i => i == input ? i with { ForwardToMain = !i.ForwardToMain } : i).ToArray() });
        ForwardMain.IsChecked = SelectedInput?.ForwardToMain == true;
    }
    async void ToggleLan(object sender, RoutedEventArgs e)
    {
        if (SelectedInput is not Input input) return;
        if (!input.Lan && !await ShowDialog(Dialogs.Message("允许局域网访问？",
            $"端口 {input.Port} 将在所有 IPv4 网卡上监听。任何能访问此端口的设备都可以发送 OSC 控制消息。", "允许访问"))) return;
        Apply(Config with { Inputs = Config.Inputs.Select(i => i == input ? i with { Lan = !i.Lan } : i).ToArray() });
    }

    void Trust(object sender, RoutedEventArgs e)
    {
        if (SelectedInput != null && Selected is { CanTrust: true })
            Apply(Config with { Trusted = new(Config.Trusted) { [Selected.Path] = SelectedInput.Port } });
    }
    void UndoTrust(object sender, RoutedEventArgs e) => Untrust(Selected?.Path);
    void Revoke(object sender, RoutedEventArgs e)
    {
        if (Trusts.SelectedItem is TrustItem item) Untrust(item.Path);
    }
    void Untrust(string? path)
    {
        if (path == null) return;
        var trusted = new Dictionary<string, int>(Config.Trusted);
        if (trusted.Remove(path)) Apply(Config with { Trusted = trusted });
    }
    void ShowPathContextMenu(UIElement sender, ContextRequestedEventArgs e)
    {
        bool positioned = e.TryGetPosition(Paths, out var point);
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source != null && source is not ListViewItem) source = VisualTreeHelper.GetParent(source);
        var container = source as ListViewItem;
        var row = container == null ? positioned ? null : Selected : Paths.ItemFromContainer(container) as PathRow;
        if (row == null) return;

        Paths.SelectedItem = row;
        UpdateActions();
        int trusted = Config.Trusted.GetValueOrDefault(row.Path);
        int? inputPort = SelectedInput?.Port;
        string path = row.Path;
        bool expectedTrusted = trusted != 0;
        var menu = pathMenu ??= new MenuFlyout();
        var item = new MenuFlyoutItem
        {
            Text = expectedTrusted ? "取消信任路径" : "信任路径",
            IsEnabled = expectedTrusted || TrustButton.IsEnabled
        };
        item.Click += (_, args) =>
        {
            if (Selected?.Path != path || SelectedInput?.Port != inputPort ||
                Config.Trusted.GetValueOrDefault(path) != trusted) return;
            if (expectedTrusted) Untrust(path);
            else Trust(this, args);
        };
        menu.Items.Clear();
        menu.Items.Add(item);
        if (positioned) menu.ShowAt(Paths, point);
        else if (container != null) menu.ShowAt(container);
        else menu.ShowAt(Paths);
        e.Handled = true;
    }
    async void CopySelected(object sender, RoutedEventArgs e) => await EditRule(null, Selected?.Path);
    async void NewRule(object sender, RoutedEventArgs e) => await EditRule(null, null);
    async void EditSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is Rule rule) await EditRule(rule, rule.Path);
    }

    async void CopyRow(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.C || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        string? text = ((ListView)sender).SelectedItem switch
        {
            PathRow row => $"{row.Path}\t{row.Value}\t{row.Count}\t{row.LastText}\t{row.State}",
            RuleItem rule => $"{rule.Scope}\t{rule.Mode}\t{rule.Path}\t{rule.Output}",
            TrustItem item => $"{item.Path}\t{item.Port}",
            _ => null
        };
        if (text == null) return;
        e.Handled = true;
        var package = new DataPackage();
        package.SetText(text);
        try { Clipboard.SetContent(package); }
        catch (COMException error) { await ShowDialog(Dialogs.Message("无法复制到剪贴板", error.Message)); }
    }
    void DeleteRule(object sender, RoutedEventArgs e)
    {
        if (SelectedRule != null) Apply(Config with { Copies = Config.Copies.Where((_, i) => i != Rules.SelectedIndex).ToArray() });
    }
}
