using System.Windows;
using System.Windows.Controls;
using Ui = Wpf.Ui.Controls;

namespace OscRouter;

internal partial class MainWindow
{
    static Ui.TextBox Field(string text) => new() { Text = text };

    void Edit(string title, string hint, int initialPort, Func<int, bool> apply, params (string label, Control field)[] fields)
    {
        var dialog = new Ui.FluentWindow
        {
            Owner = this, Title = title, FontFamily = FontFamily, FontSize = 14,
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
                info.Text = "请输入 1 到 65535 之间的 UDP 端口。";
                info.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
                port.Focus();
                return;
            }
            if (apply(number)) dialog.DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        form.Children.Add(buttons);
        dialog.ShowDialog();
    }

    void ChangeTarget(object sender, RoutedEventArgs e)
    {
        var host = Field(Config.Main.Host);
        Edit("VRChat 目标", "默认 127.0.0.1:9000。所有允许的消息都会发往此目标。", Config.Main.Port,
            port => Apply(Config with { Main = new(host.Text.Trim(), port) }), ("IPv4 地址", host));
    }

    void AddInput(object sender, RoutedEventArgs e)
    {
        var lan = new CheckBox { Content = "允许局域网输入（0.0.0.0）" };
        int next = Math.Min(65535, Config.Inputs.Select(i => i.Port).DefaultIfEmpty(9099).Max() + 1);
        Edit("添加监听端口", "默认只接收本机消息。开放后所有可达此端口的设备均可发送控制消息。", next, port =>
        {
            if (!Apply(Config with { Inputs = [.. Config.Inputs, new(port, lan.IsChecked == true)] }, port)) return false;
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
                var copy = new Rule((scope.SelectedItem as Input)?.Port ?? 0, (Match)mode.SelectedItem, pattern.Text.Trim(), new(host.Text.Trim(), port));
                if (!Apply(Config with { Copies = Config.Copies.Where(r => r != rule).Append(copy).Distinct().ToArray() })) return false;
                Navigation.SelectedIndex = 1;
                Rules.SelectedIndex = Array.IndexOf(Config.Copies, copy);
                Rules.ScrollIntoView(Rules.SelectedItem);
                return true;
            }, ("来源入口", scope), ("匹配方式", mode), ("OSC 路径", pattern), ("目标 IPv4", host));
    }
}
