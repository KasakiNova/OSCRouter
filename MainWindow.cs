using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Ui = Wpf.Ui.Controls;

namespace OscRouter;

internal partial class MainWindow : Ui.FluentWindow
{
    static readonly DependencyProperty WindowsAccentProperty = DependencyProperty.Register(
        "WindowsAccent", typeof(Color), typeof(MainWindow), new PropertyMetadata((_, e) =>
            ApplicationAccentColorManager.Apply((Color)e.NewValue, ApplicationThemeManager.GetAppTheme(), systemAccentColor: true)));
    readonly Router router;
    readonly string file;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly ObservableCollection<PathRow> rows = [];
    Settings Config => router.Settings;
    Input? Current => (Inputs.SelectedItem as PortItem)?.Input;
    PathRow? Selected => Paths.SelectedItem as PathRow;
    Rule? SelectedRule => (Rules.SelectedItem as RuleItem)?.Rule;
    WindowState previous = WindowState.Normal;
    long received, lastPacket;
    bool reloading;

    record PortItem(Input Input)
    {
        public int Port => Input.Port;
        public string Scope => Input.Lan ? "局域网" : "仅本机";
    }
    record RuleItem(Rule Rule)
    {
        public string Scope => Rule.InputPort == 0 ? "全部端口" : Rule.InputPort.ToString();
    }

    internal sealed class PathRow : INotifyPropertyChanged
    {
        Reading data;
        public string Path => data.Path;
        public string Value => data.Value;
        public long Count => data.Count;
        public DateTime Last => data.Last;
        public string State { get; private set; } = "";
        public Brush Color { get; private set; } = Brushes.Transparent;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(Reading item, string state, Brush color)
        {
            if (data == item && State == state && Color == color) return;
            data = item;
            State = state;
            Color = color;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public MainWindow(Router router, string file)
    {
        this.router = router;
        this.file = file;
        InitializeComponent();
        SetResourceReference(WindowsAccentProperty, SystemColors.AccentColorKey);
        SyncTheme();
        CloseToTray.IsChecked = Config.CloseToTray;
        CloseToTray.Click += (_, _) => SavePreferences(Config.DarkMode);
        Closing += MinimizeOnClose;
        SystemEvents.UserPreferenceChanged += WindowsPreferencesChanged;
        bool Matches(PathRow row) => row.Path.Contains(Search.Text, StringComparison.OrdinalIgnoreCase);
        var view = new ListCollectionView(rows) { Filter = item => Matches((PathRow)item) };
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
            rows.Clear();
            if (Navigation.SelectedIndex != 0) Navigation.SelectedIndex = 0;
            else Navigate();
        };
        Paths.SelectionChanged += (_, _) => UpdateActions();
        Rules.SelectionChanged += (_, _) => UpdateActions();
        Trusts.SelectionChanged += (_, _) => UpdateActions();
        timer.Tick += (_, _) => RefreshMonitor();
        Loaded += (_, _) =>
        {
            Navigation.SelectedIndex = 0;
            if (!Apply(Config, save: false)) Reload(null);
            timer.Start();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                timer.Stop();
            else
            {
                previous = WindowState;
                RefreshMonitor();
                timer.Start();
            }
        };
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= WindowsPreferencesChanged;
            timer.Stop();
            Tray.Dispose();
        };
    }

    static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

    void WindowsPreferencesChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (Config.DarkMode == null) SyncTheme();
        });

    void SyncTheme()
    {
        // The Windows app mode can differ from the desktop theme and taskbar mode.
        bool dark = Config.DarkMode ?? (Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0);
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

    void SavePreferences(bool? dark)
    {
        try
        {
            bool closeToTray = CloseToTray.IsChecked == true;
            (Config with { DarkMode = dark, CloseToTray = closeToTray }).Save(file);
            Config.DarkMode = dark;
            Config.CloseToTray = closeToTray;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CloseToTray.IsChecked = Config.CloseToTray;
            MessageBox.Show(this, ex.Message, "无法保存偏好设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        SyncTheme();
    }

    void MinimizeOnClose(object? sender, CancelEventArgs e)
    {
        if (!Config.CloseToTray || !Tray.IsRegistered) return;
        e.Cancel = true;
        WindowState = WindowState.Minimized;
        Hide();
    }

    void Restore(object sender, RoutedEventArgs e)
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = previous;
        Activate();
    }
    void Exit(object sender, RoutedEventArgs e)
    {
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
        ScopeButton.IsEnabled = RemoveButton.IsEnabled = Current != null;
        CopyButton.IsEnabled = Selected != null;
        int trusted = Selected == null ? 0 : Config.Trusted.GetValueOrDefault(Selected.Path);
        TrustButton.IsEnabled = Selected != null && Current != null && trusted != Current.Port;
        UndoButton.IsEnabled = trusted != 0;
        EditButton.IsEnabled = DeleteButton.IsEnabled = SelectedRule != null;
        RevokeButton.IsEnabled = Trusts.SelectedItem != null;
    }

    void RefreshMonitor()
    {
        long total = router.Received;
        if (received != total) { received = total; lastPacket = Environment.TickCount64; }
        bool busy = received > 0 && Environment.TickCount64 - lastPacket < 1000;
        Activity.Text = router.Active == 0 ? "未监听" : busy ? "正在接收" : "监听中";
        var accent = (Brush)FindResource("AccentFillColorDefaultBrush");
        var muted = (Brush)FindResource("TextFillColorSecondaryBrush");
        var warning = (Brush)FindResource("SystemFillColorCautionBrush");
        StatusDot.Fill = router.Active == 0 ? warning : busy ? accent : muted;
        Counters.Foreground = router.Errors > 0 ? warning : muted;
        Counters.Text = $"监听  {router.Active}/{Config.Inputs.Length}      收包  {total:N0}      VRChat 已发  {router.Forwarded:N0}      副本  {router.Copied:N0}      无效  {router.Invalid:N0}      错误  {router.Errors:N0}  {router.LastError}" +
            (router.Traffic.NotDisplayed > 0 ? $"    未显示  {router.Traffic.NotDisplayed}" : "");
        Counters.ToolTip = Counters.Text;
        if (Navigation.SelectedIndex != 0) return;
        var readings = Current is Input input ? router.Traffic.Read(input.Port) : [];
        bool conflict = false;
        var now = DateTime.Now;
        // Traffic appends paths in first-seen order. Keep row identity through live updates and filtering.
        for (int i = 0; i < readings.Length; i++)
        {
            var r = readings[i];
            int trusted = Config.Trusted.GetValueOrDefault(r.Path);
            bool active = (now - r.Last).TotalSeconds < 1;
            bool blocked = trusted != 0 && trusted != Current?.Port;
            conflict |= r.MultipleSenders || (r.Shared && trusted == 0);
            var (state, brush) = blocked ? ($"已拦截 · 信任 {trusted}", warning) :
                r.MultipleSenders ? ("同入口冲突 · 请拆分", warning) :
                trusted != 0 ? ("可信入口", accent) : r.Shared ? ("多入口冲突", warning) :
                active ? ("活跃", accent) : ("空闲", muted);
            var row = i < rows.Count ? rows[i] : new PathRow();
            row.Update(r, state, brush);
            if (i == rows.Count) rows.Add(row);
        }
        Notice.Foreground = conflict ? warning : muted;
        Notice.Text = conflict ? "同一路径有多个来源。可选定可信入口；同一入口的来源请先分配到不同端口。" :
            $"{readings.Length} 条路径    ·    指定可信入口后，该路径只从此入口发往 VRChat 和复制目标。";
        UpdateEmpty();
    }

    void UpdateEmpty()
    {
        EmptyPaths.Visibility = VisibleIf(Paths.Items.Count == 0);
        if (Paths.Items.Count != 0) return;
        (EmptyTitle.Text, EmptyHint.Text) = Current == null ? ("未添加入口", "在左侧添加一个 UDP 监听端口。") :
            router.Active == 0 ? ("监听未启动", "检查端口占用后，点击重新监听。") :
            Search.Text.Length > 0 ? ("没有匹配的路径", "试试其他关键词或清空搜索。") :
            ("等待 OSC 消息", Current.Lan ? $"将来源指向本机的局域网 IPv4 地址，UDP 端口 {Current.Port}。" :
                $"将来源软件的 UDP 目标设置为 127.0.0.1:{Current.Port}。");
    }

    void Reload(int? select)
    {
        int? port = select ?? Current?.Port;
        reloading = true;
        Inputs.ItemsSource = Config.Inputs.Select(i => new PortItem(i)).ToArray();
        Inputs.SelectedIndex = Config.Inputs.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(Config.Inputs, i => i.Port == port));
        reloading = false;
        rows.Clear();
        TargetAddress.Text = Config.Main.ToString();
        Rules.ItemsSource = Config.Copies.Select(r => new RuleItem(r)).ToArray();
        Trusts.ItemsSource = Config.Trusted.ToArray();
        EmptyRules.Visibility = VisibleIf(Config.Copies.Length == 0);
        EmptyTrusts.Visibility = VisibleIf(Config.Trusted.Count == 0);
        Navigate();
    }

    bool Apply(Settings settings, int? select = null, bool save = true)
    {
        try { router.Apply(settings, save ? file : null); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Net.NetworkInformation.NetworkInformationException)
        {
            MessageBox.Show(OwnedWindows.OfType<Window>().FirstOrDefault() ?? this, e.Message, "无法应用设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        Reload(select);
        return true;
    }

    void Retry(object sender, RoutedEventArgs e) => Apply(Config, save: false);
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
        if (Current != null && Selected != null)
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
        if (SelectedRule is Rule rule) Apply(Config with { Copies = Config.Copies.Where(c => c != rule).ToArray() });
    }
}
