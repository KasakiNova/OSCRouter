using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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

    readonly DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
    readonly bool manual;
    int pending;
    internal bool RestorePending => Volatile.Read(ref pending) != 0;
    internal MainWindow? MainWindow { get; private set; }
    internal int ExitCode { get; private set; }

    // Bundled WinUI files are extracted to a cache, but portable settings belong next to the EXE.
    public App() : this(Environment.ProcessPath is string path && !Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
        ? Path.GetDirectoryName(path)! : AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) { }

    internal App(bool manual) : this() => this.manual = manual;

    internal App(string programDirectory, string localDirectory)
    {
        this.programDirectory = programDirectory;
        this.localDirectory = localDirectory;
        InitializeComponent();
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

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (manual) return;
        UnhandledException += (_, error) =>
        {
            Log(error.Exception);
            error.Handled = true;
            ExitCode = Environment.ExitCode = 1;
            MainWindow?.ExitApplication();
            Exit();
        };
        AppDomain.CurrentDomain.UnhandledException += Fatal;
        TaskScheduler.UnobservedTaskException += Unobserved;
        Window? startup = null;
        async Task<bool> Prompt(string title, string message, string? primary = null)
        {
            if (startup == null)
            {
                var root = new Grid { Background = (Microsoft.UI.Xaml.Media.Brush)Resources["SolidBackgroundFillColorBaseBrush"] };
                startup = new Window { Title = "OSC 路由器", Content = root };
                MainWindow.SizeWindow(startup, 570, 390);
                var loaded = new TaskCompletionSource();
                root.Loaded += (_, _) => loaded.TrySetResult();
                startup.Activate();
                await loaded.Task;
            }
            var dialog = Dialogs.Message(title, message, primary);
            dialog.XamlRoot = startup.Content.XamlRoot;
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        try
        {
            var location = ConfigLocation.Resolve(programDirectory, localDirectory);
            file = location.FileName;
            try
            {
                if (!Acquire(file)) return;
            }
            catch (UnauthorizedAccessException)
            {
                await Prompt("无法访问单实例通知", "请检查是否已在其他账户或不同权限下启动，关闭已有实例后重试。");
                ExitCode = 1;
                return;
            }
            location.Migrate();
            router = await location.OpenRouterAsync(message => Prompt("配置无法读取",
                $"{message}\n{file}\n\n备份损坏的配置并恢复默认设置？取消将保留原文件并退出。", "备份并恢复"));
            if (router == null) { ExitCode = 1; return; }
            MainWindow = new MainWindow(router, file);
            MainWindow.Closed += (_, _) => Cleanup();
            MainWindow.Activate();
            activation = ThreadPool.RegisterWaitForSingleObject(wake!, (_, _) =>
            {
                if (Interlocked.Exchange(ref pending, 1) != 0) return;
                if (!queue.TryEnqueue(() =>
                {
                    Interlocked.Exchange(ref pending, 0);
                    MainWindow?.RestoreWindow();
                })) Interlocked.Exchange(ref pending, 0);
            }, null, Timeout.Infinite, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                  ArgumentException or NotSupportedException or SocketException or NetworkInformationException)
        {
            await Prompt("无法启动 OSC 路由器", $"{ex.Message}\n配置：{file}");
            ExitCode = 1;
        }
        finally
        {
            startup?.Close();
            if (MainWindow == null)
            {
                Cleanup();
                Environment.ExitCode = ExitCode;
                Exit();
            }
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

    internal void Fatal(object sender, System.UnhandledExceptionEventArgs e)
    {
        try
        {
            if (e.ExceptionObject is Exception error) Log(error);
            if (queue.HasThreadAccess) MainWindow?.Tray.Dispose();
            else
            {
                var done = new TaskCompletionSource();
                if (queue.TryEnqueue(DispatcherQueuePriority.High, () =>
                {
                    MainWindow?.Tray.Dispose();
                    done.TrySetResult();
                }) && !done.Task.Wait(TimeSpan.FromSeconds(1))) Log(new TimeoutException());
            }
        }
        finally { StopRouter(); }
    }

    void StopRouter() => Interlocked.Exchange(ref router, null)?.Dispose();

    void Cleanup()
    {
        MainWindow = null;
        AppDomain.CurrentDomain.UnhandledException -= Fatal;
        TaskScheduler.UnobservedTaskException -= Unobserved;
        activation?.Unregister(null);
        try { StopRouter(); }
        finally
        {
            if (ownsInstance) instance!.ReleaseMutex();
            instance?.Dispose();
            wake?.Dispose();
        }
    }
}
