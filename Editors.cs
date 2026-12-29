using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OscRouter;

public sealed partial class MainWindow
{
    TextBlock? editorMessage;
    static TextBox Field(string text) => new() { Text = text };

    void ShowValidation(TextBlock info, string message)
    {
        info.Text = message;
        info.Foreground = Warning;
        info.StartBringIntoView();
    }

    async Task Edit(string title, string hint, int initialPort, Func<int, bool> apply, params (string label, Control field)[] fields)
    {
        var form = new StackPanel { Spacing = 12 };
        foreach (var (label, field) in fields)
        {
            if (field is TextBox text) text.Header = label;
            if (field is ComboBox combo) combo.Header = label;
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            form.Children.Add(field);
        }
        var port = Field(initialPort.ToString());
        port.Header = "UDP 端口";
        form.Children.Add(port);
        var info = new TextBlock { Name = "Validation", Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 13 };
        form.Children.Add(info);
        var dialog = new ContentDialog
        {
            Title = title, Content = form, PrimaryButtonText = "保存", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (_, e) =>
        {
            if (!int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
            {
                e.Cancel = true;
                ShowValidation(info, "请输入 1 到 65535 之间的 UDP 端口。");
                port.Focus(FocusState.Programmatic);
                return;
            }
            editorMessage = info;
            try { e.Cancel = !apply(number); }
            finally { editorMessage = null; }
        };
        await ShowDialog(dialog);
    }

    async void ChangeTarget(object sender, RoutedEventArgs e)
    {
        var host = Field(Config.Main.Host);
        await Edit("OSC 目标", "默认 127.0.0.1:9000。仅开启主路转发的入口会发往此目标。", Config.Main.Port,
            port => Apply(Config with { Main = Config.Main with { Host = host.Text.Trim(), Port = port } }), ("IPv4 地址或 localhost", host));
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

    async void AddInput(object sender, RoutedEventArgs e)
    {
        if (SuggestInputPort(Config.Inputs) is not int next)
        {
            await ShowDialog(Dialogs.Message("添加监听端口", "所有端口均已配置。"));
            return;
        }
        var lan = new CheckBox { Content = "允许局域网输入（0.0.0.0）" };
        await Edit("添加监听端口", "开放局域网后所有可达设备均可发送控制消息。来源软件请关闭 OSCQuery 自动发现并手动设置端口。9001 默认仅复制，防止回传 VRChat。", next, port =>
        {
            var input = new Input(port, lan.IsChecked == true, ForwardToMain: port != 9001);
            if (!Apply(Config with { Inputs = [.. Config.Inputs, input] }, port)) return false;
            Navigation.SelectedIndex = 0;
            return true;
        }, ("监听范围", lan));
    }

    async Task EditRule(Rule? rule, string? path)
    {
        var scope = new ComboBox();
        scope.Items.Add("所有端口");
        foreach (var input in Config.Inputs) scope.Items.Add(input.ToString());
        scope.SelectedIndex = 1 + Array.FindIndex(Config.Inputs, i => i.Port == (rule?.InputPort ?? SelectedInput?.Port));
        var mode = new ComboBox { ItemsSource = Enum.GetNames<Match>(), SelectedIndex = (int)(rule?.Mode ?? Match.精确) };
        var pattern = Field(path ?? "/");
        var host = Field(rule?.Output.Host ?? "127.0.0.1");
        await Edit(rule == null ? "新增复制规则" : "编辑复制规则", "区分大小写。通配模式下 * 不跨 /，** 可跨层，例如 /avatar/*/Eye*。",
            rule?.Output.Port ?? 9200, port =>
            {
                int source = scope.SelectedIndex == 0 ? 0 : Config.Inputs[scope.SelectedIndex - 1].Port;
                var match = (Match)mode.SelectedIndex;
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
