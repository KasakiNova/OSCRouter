using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace OscRouter;

public partial class App : Application
{
    readonly string programDirectory, localDirectory;
    readonly Lock logLock = new();
    Router? router;
    Mutex? instance;
    EventWaitHandle? wake;
    RegisteredWaitHandle? activation;
    bool ownsInstance;
    string? file;

    public App() : this(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) { }

    internal App(string programDirectory, string localDirectory)
    {
        this.programDirectory = programDirectory;
        this.localDirectory = localDirectory;
    }

    bool Acquire(string path)
    {
        string key = "OscRouter." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        // Create the auto-reset event first: a second launch during startup must not lose the wakeup.
        wake = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".wake");
        instance = new Mutex(false, key);
        try { ownsInstance = instance.WaitOne(0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance) wake.Set();
        return ownsInstance;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, error) =>
        {
            Log(error.Exception);
            error.Handled = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += Fatal;
        TaskScheduler.UnobservedTaskException += Unobserved;
        try
        {
            var location = ConfigLocation.Resolve(programDirectory, localDirectory);
            file = location.FileName;
            try
            {
                if (!Acquire(file)) { Shutdown(); return; }
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show("无法访问单实例通知。请检查是否已在其他账户或不同权限下启动，关闭已有实例后重试。",
                    "OSC 路由器", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
            location.Migrate();
            router = location.OpenRouter(message => MessageBox.Show(
                $"配置无法读取：{message}\n{file}\n\n备份损坏的配置并恢复默认设置？选择“否”将保留原文件并退出。",
                "OSC 路由器", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            if (router == null) { Shutdown(1); return; }
            var window = new MainWindow(router, file);
            MainWindow = window;
            window.Show();
            activation = ThreadPool.RegisterWaitForSingleObject(wake!, (_, _) =>
                Dispatcher.InvokeAsync(() => { if (MainWindow == window) window.RestoreWindow(); }), null, Timeout.Infinite, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                  ArgumentException or NotSupportedException or SocketException or NetworkInformationException)
        {
            MessageBox.Show($"无法启动 OSC 路由器：{ex.Message}\n配置：{file}", "OSC 路由器", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal void Log(Exception exception)
    {
        if (file == null) return;
        try
        {
            string log = Path.Combine(Path.GetDirectoryName(file)!, "OscRouter.crash.log");
            var error = exception.GetBaseException();
            // Keep method names without exception messages or source file paths.
            string trace = new System.Diagnostics.StackTrace(error, false).ToString();
            string entry = $"{DateTimeOffset.Now:O} {error.GetType().FullName} 0x{error.HResult:X8}\n{trace[..Math.Min(trace.Length, 2048)]}\n";
            lock (logLock)
            {
                if (File.Exists(log) && new FileInfo(log).Length + Encoding.UTF8.GetByteCount(entry) > 64 * 1024)
                    File.WriteAllText(log, entry);
                else File.AppendAllText(log, entry);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(e.GetType().Name); }
    }

    void Unobserved(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log(e.Exception);
        e.SetObserved();
    }

    internal void Fatal(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            if (e.ExceptionObject is Exception error) Log(error);
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.Invoke(() =>
            {
                if (MainWindow is MainWindow window) window.Tray.Dispose();
            }, System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(1));
        }
        catch (Exception cleanup) when (cleanup is TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            Log(cleanup);
        }
        finally { StopRouter(); }
    }

    void StopRouter() => Interlocked.Exchange(ref router, null)?.Dispose();

    protected override void OnExit(ExitEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException -= Fatal;
        TaskScheduler.UnobservedTaskException -= Unobserved;
        activation?.Unregister(null);
        try { StopRouter(); }
        finally
        {
            if (ownsInstance) instance!.ReleaseMutex();
            instance?.Dispose();
            wake?.Dispose();
            base.OnExit(e);
        }
    }
}
