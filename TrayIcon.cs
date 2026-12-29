using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace OscRouter;

internal sealed class TrayIcon : IDisposable
{
    const uint Callback = 0x8000 + 71; // WM_APP
    const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    const ushort Select = 0x400, KeySelect = 0x401, ContextMenu = 0x7B;
    readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    readonly Window owner;
    readonly Action restore, exit;
    readonly SubclassProc procedure;
    NotifyIconData data;
    Window? menuHost;
    bool disposed;

    internal bool IsRegistered { get; private set; }

    internal TrayIcon(Window owner, Action restore, Action exit)
    {
        this.owner = owner;
        this.restore = restore;
        this.exit = exit;
        procedure = WindowMessage;
        data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = WinRT.Interop.WindowNative.GetWindowHandle(owner),
            Id = 1,
            Flags = 1 | 2 | 4 | 0x80, // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
            Message = Callback,
            Tip = "OSC 路由器",
            Version = 4,
            Icon = LoadImageW(0, Path.Combine(AppContext.BaseDirectory, "Router.ico"), 1, 0, 0, 0x10 | 0x40)
        };
        if (data.Icon != 0 && taskbarCreated != 0 && SetWindowSubclass(data.Window, procedure, 1, 0))
            Register();
    }

    void Register()
    {
        // A taskbar settings change can also send TaskbarCreated without dropping the icon.
        IsRegistered = Shell_NotifyIconW(Add, in data) || Shell_NotifyIconW(Modify, in data);
        if (IsRegistered && !Shell_NotifyIconW(SetVersion, in data))
        {
            Shell_NotifyIconW(Delete, in data);
            IsRegistered = false;
        }
    }

    nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint reference)
    {
        if (message == taskbarCreated)
        {
            owner.DispatcherQueue.TryEnqueue(() =>
            {
                if (disposed) return;
                Register();
                if (!IsRegistered && !owner.AppWindow.IsVisible) Open();
            });
        }
        if (message != Callback) return DefSubclassProc(hwnd, message, wParam, lParam);
        if (IsRegistered && (ushort)(lParam >> 16) == data.Id)
        {
            switch ((ushort)lParam)
            {
                case Select:
                case KeySelect:
                    owner.DispatcherQueue.TryEnqueue(Open);
                    break;
                case ContextMenu:
                    QueueMenu((short)wParam, (short)(wParam >> 16));
                    break;
            }
        }
        return 0;
    }

    void QueueMenu(int x, int y) => owner.DispatcherQueue.TryEnqueue(() => ShowMenu(x, y));

    void ShowMenu(int x, int y)
    {
        if (disposed || menuHost != null) return;
        // A hidden window or a ContentDialog cannot serve as the flyout's input root.
        var anchor = new Grid { RequestedTheme = ((FrameworkElement)owner.Content).ActualTheme };
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        var openItem = new MenuFlyoutItem { Text = "打开 OSC 路由器" };
        var exitItem = new MenuFlyoutItem { Text = "退出并停止转发" };
        openItem.Click += (_, _) => Open();
        exitItem.Click += (_, _) => owner.DispatcherQueue.TryEnqueue(Exit);
        menu.Items.Add(openItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(exitItem);

        var host = menuHost = new Window { Content = anchor };
        host.AppWindow.IsShownInSwitchers = false;
        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.SetBorderAndTitleBar(false, false);
        host.AppWindow.SetPresenter(presenter);
        host.AppWindow.MoveAndResize(new RectInt32(x, y, 1, 1));
        void OnClosed(object sender, WindowEventArgs args)
        {
            menuHost = null;
            host.Closed -= OnClosed;
            host.Activated -= OnActivated;
            menu.Closed -= OnDismissed;
        }
        void OnActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) menu.Hide();
        }
        void OnDismissed(object? sender, object args) => host.Close();
        void OnLoaded(object sender, RoutedEventArgs args)
        {
            anchor.Loaded -= OnLoaded;
            menu.ShowAt(anchor, new Windows.Foundation.Point(0, 0));
        }
        host.Closed += OnClosed;
        host.Activated += OnActivated;
        menu.Closed += OnDismissed;
        anchor.Loaded += OnLoaded;
        host.Activate();
    }

    internal void Open()
    {
        if (!disposed) restore();
    }

    internal void Exit()
    {
        if (!disposed) exit();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (IsRegistered) Shell_NotifyIconW(Delete, in data);
        IsRegistered = false;
        RemoveWindowSubclass(data.Window, procedure, 1);
        if (data.Icon != 0) DestroyIcon(data.Icon);
        menuHost?.Close();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint reference);

    [DllImport("comctl32.dll")]
    static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint reference);
    [DllImport("comctl32.dll")]
    static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")]
    static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint LoadImageW(nint instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(nint icon);
    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern bool Shell_NotifyIconW(uint message, in NotifyIconData data);
}
