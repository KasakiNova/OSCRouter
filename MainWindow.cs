using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Ui = Wpf.Ui.Controls;

namespace OscRouter;

internal partial class MainWindow : Ui.FluentWindow
{
    static readonly DependencyProperty WindowsAccentProperty = DependencyProperty.Register(
        "WindowsAccent", typeof(Color), typeof(MainWindow), new PropertyMetadata((d, e) =>
        {
            ApplicationAccentColorManager.Apply((Color)e.NewValue, ApplicationThemeManager.GetAppTheme(), systemAccentColor: true);
            if (d is MainWindow { IsLoaded: true } window) window.RefreshMonitor();
        }));
    readonly Router router;
    readonly string file;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly List<PathRow> rows = [];
    readonly ListCollectionView view;
    int? displayedPort;
    Settings Config => router.Settings;
    Input? Current => (Inputs.SelectedItem as PortItem)?.Input;
    PathRow? Selected => Paths.SelectedItem as PathRow;
    Rule? SelectedRule => (Rules.SelectedItem as RuleItem)?.Rule;
    WindowState previous = WindowState.Normal;
    long received, lastPacket;
    int refreshQueued;
    bool reloading, closed;

    internal sealed class PortItem(Input input) : INotifyPropertyChanged
    {
        public Input Input => input;
        public int Port => input.Port;
        public string Scope => input.Lan ? "局域网" : "仅本机";
        public string Status { get; private set; } = "";
        public string? Error { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public string? Detail { get; private set; }

        public void Update(string? error, string? warning, bool conflict)
        {
            string status = error != null ? "失败" : conflict ? "冲突" : warning != null ? "仅 IPv4" : input.ForwardToMain ? "" : "仅复制";
            if (Status == status && Detail == (error ?? warning) && Error == error) return;
            Status = status;
            Error = error;
            Detail = error ?? warning;
            PropertyChanged?.Invoke(this, new(nameof(Status)));
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
    }
    record RuleItem(Rule Rule)
    {
        public string Scope => Rule.InputPort == 0 ? "全部端口" : Rule.InputPort.ToString();
    }

    internal sealed class PathRow : INotifyPropertyChanged
    {
        static readonly PropertyChangedEventArgs PathChanged = new(nameof(Path)), ValueChanged = new(nameof(Value)), CountChanged = new(nameof(Count)),
            LastChanged = new(nameof(Last)), StateChanged = new(nameof(State)), ColorChanged = new(nameof(Color));
        Reading data;
        public bool CanTrust => !data.MultipleSenders || data.Shared;
        public string Path => data.Path;
        public string Value => data.Value;
        public long Count => data.Count;
        public DateTime Last => data.Last;
        public string State { get; private set; } = "";
        public Brush Color { get; private set; } = Brushes.Transparent;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(Reading item, string state, Brush color)
        {
            bool replaced = data.Path != item.Path;
            bool changed = replaced || data.Count != item.Count || data.LastTick != item.LastTick;
            bool stateChanged = replaced || State != state, colorChanged = Color != color;
            data = item;
            State = state;
            Color = color;
            if (PropertyChanged is not { } notify) return;
            if (replaced) notify(this, PathChanged);
            if (changed)
            {
                notify(this, CountChanged);
                notify(this, LastChanged);
                notify(this, ValueChanged);
            }
            if (stateChanged) notify(this, StateChanged);
            if (colorChanged) notify(this, ColorChanged);
        }
    }

    public MainWindow(Router router, string file)
    {
        this.router = router;
        this.file = file;
        SyncRendering();
        SourceInitialized += (_, _) => SyncRendering();
        InitializeComponent();
        SetResourceReference(WindowsAccentProperty, SystemColors.AccentColorKey);
        SyncTheme();
        GpuRendering.IsChecked = Config.UseGpuRendering;
        GpuRendering.Click += (_, _) => SavePreferences(Config.DarkMode);
        CloseToTray.IsChecked = Config.CloseToTray;
        CloseToTray.Click += (_, _) => SavePreferences(Config.DarkMode);
        Closing += MinimizeOnClose;
        SystemEvents.UserPreferenceChanged += WindowsPreferencesChanged;
        bool Matches(PathRow row) => row.Path.Contains(Search.Text, StringComparison.OrdinalIgnoreCase);
        view = new ListCollectionView(rows) { Filter = item => Matches((PathRow)item) };
        Paths.ItemsSource = view;
        Search.TextChanged += (_, _) =>
        {
            if (Selected is { } row && !Matches(row)) Paths.UnselectAll();
            view.Refresh();
            UpdateActions();
            UpdateEmpty();
        };
        Navigation.SelectionChanged += (_, _) => Navigate();
        Inputs.SelectionChanged += (_, _) =>
        {
            if (reloading) return;
            if (Navigation.SelectedIndex != 0) Navigation.SelectedIndex = 0;
            else Navigate();
        };
        Paths.SelectionChanged += (_, _) => UpdateActions();
        Rules.SelectionChanged += (_, _) => UpdateActions();
        Trusts.SelectionChanged += (_, _) => UpdateActions();
        timer.Tick += (_, _) => RefreshMonitor();
        router.Updated += RequestRefresh;
        Loaded += (_, _) =>
        {
            Navigation.SelectedIndex = 0;
            if (!Apply(Config, save: false)) Reload(null);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                Interlocked.Exchange(ref refreshQueued, 1);
                timer.Stop();
            }
            else if (IsLoaded) RefreshMonitor();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Interlocked.Exchange(ref refreshQueued, 1);
                timer.Stop();
            }
            else
            {
                previous = WindowState;
                RefreshMonitor();
            }
        };
        Closed += (_, _) =>
        {
            closed = true;
            router.Updated -= RequestRefresh;
            SystemEvents.UserPreferenceChanged -= WindowsPreferencesChanged;
            timer.Stop();
            Tray.Dispose();
        };
    }

    static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

    void WindowsPreferencesChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || e.Category is not (UserPreferenceCategory.General or
            UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Window)) return;
        Dispatcher.InvokeAsync(() => { if (IsLoaded && Config.DarkMode == null) SyncTheme(); });
    }

    static bool SystemDark()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return IsDark;
        }
    }

    void SyncTheme()
    {
        // The Windows app mode can differ from the desktop theme and taskbar mode.
        bool dark = Config.DarkMode ?? SystemDark();
        FollowSystem.IsChecked = Config.DarkMode == null;
        if (IsDark == dark && ThemeButton.Icon != null) return;
        if (IsDark != dark)
        {
            var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            ApplicationAccentColorManager.Apply((Color)GetValue(WindowsAccentProperty), theme, systemAccentColor: true);
            ApplicationThemeManager.Apply(theme, Ui.WindowBackdropType.None, updateAccent: false);
            if (IsLoaded) RefreshMonitor();
        }
        ThemeButton.Content = dark ? "切换浅色" : "切换深色";
        ThemeButton.Icon = new Ui.SymbolIcon(dark ? Ui.SymbolRegular.WeatherSunny20 : Ui.SymbolRegular.WeatherMoon20);
    }

    void ToggleTheme(object sender, RoutedEventArgs e) => SavePreferences(!IsDark);
    void ChangeFollowMode(object sender, RoutedEventArgs e) => SavePreferences(FollowSystem.IsChecked == true ? null : IsDark);

    void SyncRendering()
    {
        // Set the process preference for future dialogs and update the live window separately.
        var mode = Config.UseGpuRendering ? RenderMode.Default : RenderMode.SoftwareOnly;
        if (RenderOptions.ProcessRenderMode != mode) RenderOptions.ProcessRenderMode = mode;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is HwndTarget target) target.RenderMode = mode;
    }

    void SavePreferences(bool? dark)
    {
        try { router.UpdatePreferences(dark, CloseToTray.IsChecked == true, GpuRendering.IsChecked == true, file); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CloseToTray.IsChecked = Config.CloseToTray;
            GpuRendering.IsChecked = Config.UseGpuRendering;
            FollowSystem.IsChecked = Config.DarkMode == null;
            if (Config.CloseToTray && !Tray.IsRegistered) ShowTrayNotice(e.Message);
            else MessageBox.Show(this, e.Message, "无法保存偏好设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Config.CloseToTray || Tray.IsRegistered) TrayNotice.Visibility = Visibility.Collapsed;
        else if (TrayNotice.IsVisible) ShowTrayNotice();
        SyncRendering();
        SyncTheme();
    }

    void ShowTrayNotice(string? error = null)
    {
        TrayMessage.Text = error == null ? "托盘不可用。关闭窗口会最小化到任务栏并继续转发。" :
            "托盘不可用。偏好设置保存失败，已恢复原设置。仍可直接退出。";
        TrayMessage.ToolTip = error;
        TrayNotice.Visibility = Visibility.Visible;
    }

    void MinimizeOnClose(object? sender, CancelEventArgs e)
    {
        if (!Config.CloseToTray || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        WindowState = WindowState.Minimized;
        // WPF also raises Closing during shutdown; never wait for a response here.
        if (!Tray.IsRegistered) ShowTrayNotice();
        else
        {
            TrayNotice.Visibility = Visibility.Collapsed;
            Hide();
        }
    }

    void Restore(object sender, RoutedEventArgs e) => RestoreWindow();

    internal void RestoreWindow()
    {
        if (closed || Dispatcher.HasShutdownStarted) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = previous;
        (OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible) ?? this).Activate();
    }
    void Exit(object sender, RoutedEventArgs e)
    {
        foreach (var dialog in OwnedWindows.OfType<Window>().ToArray()) dialog.Close();
        Closing -= MinimizeOnClose;
        Close();
    }
    static Visibility VisibleIf(bool flag) => flag ? Visibility.Visible : Visibility.Collapsed;

    void Navigate()
    {
        int page = Navigation.SelectedIndex;
        MonitorPage.Visibility = VisibleIf(page == 0);
        RulesPage.Visibility = VisibleIf(page == 1);
        TrustPage.Visibility = VisibleIf(page == 2);
        Heading.Text = page switch
        {
            1 => "复制规则", 2 => "可信入口",
            _ => Current == null ? "实时路径" : $"实时路径   /   {Current.Port}"
        };
        RefreshMonitor();
        UpdateActions();
    }

    void UpdateActions()
    {
        ScopeButton.IsEnabled = RemoveButton.IsEnabled = ForwardMain.IsEnabled = Current != null;
        ForwardMain.IsChecked = Current?.ForwardToMain == true;
        CopyButton.IsEnabled = Selected != null;
        int trusted = Selected == null ? 0 : Config.Trusted.GetValueOrDefault(Selected.Path);
        TrustButton.IsEnabled = Selected is { CanTrust: true } && Current != null && trusted != Current.Port;
        UndoButton.IsEnabled = trusted != 0;
        EditButton.IsEnabled = DeleteButton.IsEnabled = SelectedRule != null;
        RevokeButton.IsEnabled = Trusts.SelectedItem != null;
    }

    void RequestRefresh()
    {
        // Coalesce receiver threads without dispatching one UI operation per datagram.
        if (Volatile.Read(ref refreshQueued) != 0 || Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        // Visibility/state changes take a fresh snapshot and rearm the queue on restore.
        Dispatcher.InvokeAsync(() => { if (IsVisible && WindowState != WindowState.Minimized) timer.Start(); });
    }

    internal void RefreshMonitor()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        // Arm before taking the snapshot so a packet arriving during refresh isn't lost.
        Interlocked.Exchange(ref refreshQueued, 0);
        long total = Volatile.Read(ref router.Received);
        long now = Environment.TickCount64;
        if (received != total) { received = total; lastPacket = now; }
        bool busy = received > 0 && now - lastPacket < 1000;
        var accent = (Brush)FindResource("AccentFillColorDefaultBrush");
        var muted = (Brush)FindResource("TextFillColorSecondaryBrush");
        var warning = (Brush)FindResource("SystemFillColorCautionBrush");
        var errors = router.PortErrors;
        var warnings = router.PortWarnings;
        var config = Config;
        bool conflicts = false;
        if (Inputs.ItemsSource is PortItem[] ports)
            foreach (var port in ports)
            {
                bool conflict = router.Traffic.HasConflict(port.Port, config.Trusted);
                conflicts |= conflict;
                port.Update(errors.GetValueOrDefault(port.Port), warnings.GetValueOrDefault(port.Port), conflict);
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
            $"收包  {total:N0}    VRChat 已发  {forwarded:N0}    副本  {copied:N0}    无效  {invalid:N0}    错误  {failures:N0}  {router.LastError}" +
            (omitted > 0 ? $"    未显示或已淘汰  {omitted:N0}" : "");
        Counters.ToolTip = Counters.Text;
        if (Navigation.SelectedIndex != 0)
        {
            timer.IsEnabled = busy || conflicts;
            return;
        }

        int? current = Current?.Port;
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
                    Paths.UnselectAll();
                    selected = null;
                }
                // Only a filtered view can change membership when an LRU slot is reused.
                reset |= filtered;
            }
            row.Update(r, state, brush);
        }
        if (reset)
        {
            view.Refresh();
            Paths.SelectedItem = selected != null && view.Contains(selected) ? selected : null;
        }
        timer.IsEnabled = busy || conflicts || warn || separate;
        Notice.Foreground = warn ? warning : muted;
        Notice.Text = $"{readings.Length} 条路径    ·    " +
            (split ? "同一入口的多个来源请先拆分端口。" : warn ? "多个入口发往相同目标，可选择可信入口。" :
                separate ? "多来源未命中共同目标，无需处理。" : "") +
            "信任当前入口后，其他入口转发此路径的主路和所有副本都将被拦截。";
        UpdateActions();
        UpdateEmpty();
    }

    void UpdateEmpty()
    {
        if (Current is { } input && router.PortErrors.TryGetValue(input.Port, out var failure))
        {
            Notice.Text = $"端口 {input.Port} 监听失败：{failure}。请检查端口占用后重新监听。";
            Notice.Foreground = (Brush)FindResource("SystemFillColorCautionBrush");
        }
        PortWarning.Text = Current is { } port && router.PortWarnings.TryGetValue(port.Port, out var warning)
            ? $"端口 {port.Port} 仅 IPv4 可用：{warning}。请检查 IPv6 端口占用后点击“重新监听”。" : "";
        PortWarning.Visibility = VisibleIf(PortWarning.Text.Length != 0);
        EmptyPaths.Visibility = VisibleIf(Paths.Items.Count == 0);
        if (Paths.Items.Count != 0) return;
        (EmptyTitle.Text, EmptyHint.Text) = Current == null ? ("未添加入口", "在左侧添加一个 UDP 监听端口。") :
            router.PortErrors.ContainsKey(Current.Port) || router.Active == 0 ? ("监听未启动", "检查端口占用后，点击重新监听。") :
            Search.Text.Length > 0 ? ("没有匹配的路径", "试试其他关键词或清空搜索。") :
            ("等待 OSC 消息", Current.Lan ? $"将来源指向本机的局域网 IPv4 地址，UDP 端口 {Current.Port}。" :
                $"将来源软件的 UDP 目标设置为 127.0.0.1:{Current.Port}。关闭 OSCQuery 自动发现，改用手动端口。");
    }

    void Reload(int? select, Settings? previousConfig = null)
    {
        if (previousConfig?.Inputs != Config.Inputs || select != null)
        {
            int? port = select ?? Current?.Port;
            reloading = true;
            Inputs.ItemsSource = Config.Inputs.Select(i => new PortItem(i)).ToArray();
            Inputs.SelectedIndex = Config.Inputs.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(Config.Inputs, i => i.Port == port));
            reloading = false;
        }
        TargetAddress.Text = Config.Main.ToString();
        if (previousConfig?.Copies != Config.Copies)
            Rules.ItemsSource = Config.Copies.Select(r => new RuleItem(r)).ToArray();
        if (previousConfig?.Trusted != Config.Trusted)
            Trusts.ItemsSource = Config.Trusted.ToArray();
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
            else MessageBox.Show(this, e.Message, "无法应用设置", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    void ToggleForward(object sender, RoutedEventArgs e)
    {
        if (Current is not Input input) return;
        if (input is { Port: 9001, ForwardToMain: false } &&
            !Confirm("9001 通常接收 VRChat 的输出。转回主路可能引发参数回声或循环，仍要开启吗？"))
        {
            ForwardMain.IsChecked = false;
            return;
        }
        Apply(Config with { Inputs = Config.Inputs.Select(i => i == input ? i with { ForwardToMain = !i.ForwardToMain } : i).ToArray() });
        ForwardMain.IsChecked = Current?.ForwardToMain == true;
    }
    bool Confirm(string message) => MessageBox.Show(this, message, "确认修改", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    void ToggleLan(object sender, RoutedEventArgs e)
    {
        if (Current is not Input input) return;
        if (!input.Lan && !Confirm($"开放 {input.Port} 到所有 IPv4 网卡？所有可达该端口的设备均可发送控制消息。")) return;
        Apply(Config with { Inputs = Config.Inputs.Select(i => i == input ? i with { Lan = !i.Lan } : i).ToArray() });
    }
    void RemoveInput(object sender, RoutedEventArgs e)
    {
        if (Current is not Input input || !Confirm($"移除 {input.Port} 及其专属复制规则和信任选择？对应路径将恢复允许所有入口。")) return;
        Apply(Config with { Inputs = Config.Inputs.Where(i => i != input).ToArray(),
            Copies = Config.Copies.Where(r => r.InputPort != input.Port).ToArray(),
            Trusted = Config.Trusted.Where(t => t.Value != input.Port).ToDictionary() });
    }
    void Trust(object sender, RoutedEventArgs e)
    {
        if (Current != null && Selected is { CanTrust: true })
            Apply(Config with { Trusted = new(Config.Trusted) { [Selected.Path] = Current.Port } });
    }
    void UndoTrust(object sender, RoutedEventArgs e) => Untrust(Selected?.Path);
    void Revoke(object sender, RoutedEventArgs e)
    {
        if (Trusts.SelectedItem is KeyValuePair<string, int> item) Untrust(item.Key);
    }
    void Untrust(string? path)
    {
        if (path == null) return;
        var trusted = new Dictionary<string, int>(Config.Trusted);
        if (trusted.Remove(path)) Apply(Config with { Trusted = trusted });
    }
    void CopySelected(object sender, RoutedEventArgs e) => EditRule(null, Selected?.Path);
    void NewRule(object sender, RoutedEventArgs e) => EditRule(null, null);
    void EditSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is Rule rule) EditRule(rule, rule.Path);
    }
    void DeleteRule(object sender, RoutedEventArgs e)
    {
        if (SelectedRule != null) Apply(Config with { Copies = Config.Copies.Where((_, i) => i != Rules.SelectedIndex).ToArray() });
    }
}
