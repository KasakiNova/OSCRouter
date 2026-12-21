using System.Text.Json;
using System.Windows;

namespace OscRouter;

public partial class App : Application
{
    Router? router;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string file = Path.Combine(AppContext.BaseDirectory, "router.json");
        try
        {
            router = new Router(Settings.Load(file));
            MainWindow = new MainWindow(router, file);
            MainWindow.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                  ArgumentException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            MessageBox.Show($"无法启动 OSC 路由器：{ex.Message}\n配置：{file}", "OSC 路由器", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        router?.Dispose();
        base.OnExit(e);
    }
}
