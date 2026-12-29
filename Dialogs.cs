using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace OscRouter;

static class Dialogs
{
    internal static ContentDialog Message(string title, string message, string? primary = null) => new()
    {
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
        PrimaryButtonText = primary ?? "",
        CloseButtonText = primary == null ? "关闭" : "取消",
        DefaultButton = ContentDialogButton.Close
    };
}

public sealed partial class MainWindow
{
    internal ContentDialog? ActiveDialog { get; private set; }

    async Task<bool> ShowDialog(ContentDialog dialog)
    {
        if (IsClosed || ActiveDialog != null) return false;
        ActiveDialog = dialog;
        dialog.XamlRoot = MainRoot.XamlRoot;
        dialog.RequestedTheme = MainRoot.RequestedTheme;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && !IsClosed; }
        finally { ActiveDialog = null; }
    }

    async void ShowAbout(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock
        {
            IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 14, LineHeight = 26
        };
        text.Inlines.Add(new Run { Text = "OSC 路由器", FontSize = 22 });
        text.Inlines.Add(new LineBreak());
        text.Inlines.Add(new Run { Text = "作者：KasakiNova\n仓库：https://github.com/KasakiNova/OSCRouter\n许可证：Apache-2.0（Apache License 2.0）" });
        await ShowDialog(new ContentDialog { Title = "关于", Content = text, CloseButtonText = "关闭" });
    }
}
