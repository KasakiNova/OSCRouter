using System.Windows;
using System.Windows.Controls;
using Ui = Wpf.Ui.Controls;

namespace OscRouter;

internal partial class MainWindow
{
    static Ui.TextBox Field(string text) => new() { Text = text };
    TextBlock? editorMessage;

    static void ShowValidation(TextBlock info, string message)
    {
        info.Text = message;
        info.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
    }

    void Edit(string title, string hint, int initialPort, Func<int, bool> apply, params (string label, Control field)[] fields)
    {
        var dialog = new Ui.FluentWindow
        {
            Owner = this, Title = title, FontFamily = FontFamily, FontSize = 14,
            WindowBackdropType = Ui.WindowBackdropType.None,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ExtendsContentIntoTitleBar = true, Width = 470, SizeToContent = SizeToContent.Height
        };
        var root = new StackPanel();
        root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
        root.Children.Add(new Ui.TitleBar { Title = title, ShowMaximize = false, ShowMinimize = false });
        var form = new StackPanel { Margin = new Thickness(24, 4, 24, 24) };
        root.Children.Add(form);
        dialog.Content = root;
        var port = Field(initialPort.ToString());
        void AddField(string name, Control field)
        {
            var label = new Label { Content = name, Target = field, Padding = new Thickness(0, 12, 0, 6) };
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            form.Children.Add(label);
            form.Children.Add(field);
        }
        foreach (var (label, field) in fields) AddField(label, field);
        AddField("UDP 端口", port);
        var info = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 14, 0, 20) };
        form.Children.Add(info);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Ui.Button { Content = "取消", IsCancel = true, MinWidth = 88 };
        var ok = new Ui.Button { Content = "保存", IsDefault = true, MinWidth = 88, Appearance = Ui.ControlAppearance.Primary, Margin = new Thickness(10, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            if (!int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
            {
                ShowValidation(info, "请输入 1 到 65535 之间的 UDP 端口。");
                port.Focus();
                return;
            }
            if (apply(number)) dialog.DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        form.Children.Add(buttons);
        editorMessage = info;
        try { dialog.ShowDialog(); }
        finally { editorMessage = null; }
    }

    void ChangeTarget(object sender, RoutedEventArgs e)
    {
        var host = Field(Config.Main.Host);
        Edit("VRChat 目标", "默认 127.0.0.1:9000。仅开启主路转发的入口会发往此目标。", Config.Main.Port,
            port => Apply(Config with { Main = Config.Main with { Host = host.Text.Trim(), Port = port } }), ("IPv4 地址或 localhost", host));
    }

    void ShowAbout(object sender, RoutedEventArgs e)
    {
        var dialog = new Ui.FluentWindow
        {
            Owner = this, Title = "关于", FontFamily = FontFamily, FontSize = 14,
            WindowBackdropType = Ui.WindowBackdropType.None,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ExtendsContentIntoTitleBar = true, Width = 460, SizeToContent = SizeToContent.Height
        };
        var root = new StackPanel();
        root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
        root.Children.Add(new Ui.TitleBar { Title = "关于 OSC 路由器", ShowMaximize = false, ShowMinimize = false });
        var content = new StackPanel { Margin = new Thickness(24, 12, 24, 24) };
        content.Children.Add(new TextBlock { Text = "OSC 路由器", FontSize = 22 });
        content.Children.Add(new TextBlock { Text = "作者：KasakiNova", Margin = new Thickness(0, 12, 0, 0) });
        content.Children.Add(new TextBlock
        {
            Text = "仓库：https://github.com/KasakiNova/OSCRouter",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        });
        content.Children.Add(new TextBlock
        {
            Text = "许可证：MITNC-1.1（MIT + No Capture License）",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 20)
        });
        content.Children.Add(new Ui.Button { Content = "关闭", IsCancel = true, MinWidth = 88, HorizontalAlignment = HorizontalAlignment.Right });
        root.Children.Add(content);
        dialog.Content = root;
        dialog.ShowDialog();
    }

    internal static int? SuggestInputPort(Input[] inputs)
    {
        int next = inputs.Select(i => i.Port).DefaultIfEmpty(9099).Max() + 1;
        if (next <= 65535) return next;
        var used = inputs.Select(i => i.Port).ToHashSet();
        if (used.Count == 65535) return null;
        next = 9100;
        while (used.Contains(next)) next = next == 65535 ? 1 : next + 1;
        return next;
    }

    void AddInput(object sender, RoutedEventArgs e)
    {
        if (SuggestInputPort(Config.Inputs) is not int next)
        {
            MessageBox.Show(this, "所有端口均已配置。", "添加监听端口");
            return;
        }
        var lan = new CheckBox { Content = "允许局域网输入（0.0.0.0）" };
        Edit("添加监听端口", "开放局域网后所有可达设备均可发送控制消息。来源软件请关闭 OSCQuery 自动发现并手动设置端口。9001 默认仅复制，防止回传 VRChat。", next, port =>
        {
            var input = new Input(port, lan.IsChecked == true, ForwardToMain: port != 9001);
            if (!Apply(Config with { Inputs = [.. Config.Inputs, input] }, port)) return false;
            Navigation.SelectedIndex = 0;
            return true;
        }, ("监听范围", lan));
    }

    void EditRule(Rule? rule, string? path)
    {
        var scope = new ComboBox();
        scope.Items.Add("所有端口");
        foreach (var input in Config.Inputs) scope.Items.Add(input);
        scope.SelectedIndex = 1 + Array.FindIndex(Config.Inputs, i => i.Port == (rule?.InputPort ?? Current?.Port));
        var mode = new ComboBox { ItemsSource = Enum.GetValues<Match>(), SelectedItem = rule?.Mode ?? Match.精确 };
        var pattern = Field(path ?? "/");
        var host = Field(rule?.Output.Host ?? "127.0.0.1");
        Edit(rule == null ? "新增复制规则" : "编辑复制规则", "区分大小写。通配模式下 * 不跨 /，** 可跨层，例如 /avatar/*/Eye*。",
            rule?.Output.Port ?? 9200, port =>
            {
                int source = (scope.SelectedItem as Input)?.Port ?? 0;
                var match = (Match)mode.SelectedItem;
                string address = pattern.Text.Trim(), hostname = host.Text.Trim();
                Rule copy = rule == null ? new(source, match, address, new(hostname, port)) : rule with
                {
                    InputPort = source, Mode = match, Path = address,
                    Output = rule.Output with { Host = hostname, Port = port }
                };
                Rule[] copies = rule == null ? [.. Config.Copies, copy] : [.. Config.Copies];
                if (rule != null) copies[Rules.SelectedIndex] = copy;
                if (!Apply(Config with { Copies = Settings.DeduplicateRules(copies) })) return false;
                Navigation.SelectedIndex = 1;
                Rules.SelectedIndex = Array.FindIndex(Config.Copies, r => Settings.SameRule(r, copy));
                Rules.ScrollIntoView(Rules.SelectedItem);
                return true;
            }, ("来源入口", scope), ("匹配方式", mode), ("OSC 路径", pattern), ("目标 IPv4 或 localhost", host));
    }
}
