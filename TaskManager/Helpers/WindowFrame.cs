using System.Globalization;
using System.Runtime.InteropServices;

namespace TaskManager.Helpers;

/// <summary>
/// The native window's frame. #wi255 1.20: the window has no native caption: <see cref="RemoveCaption"/> makes the whole window client area except the side and bottom
/// resize borders, and the page draws the window buttons (MainLayout's .win-buttons in the top-right corner, #wi266: no bar) and drives the window through <see cref="IWindowChrome"/>: a press on the bar becomes the
/// native caption drag (WM_NCLBUTTONDOWN with HTCAPTION, so snap, Aero Shake and drag-to-restore work), a press on its top edge a native resize from the top.
/// The window keeps its WS_OVERLAPPEDWINDOW style (not Photino's Chromeless, which makes a WS_POPUP: no snap, a maximised popup covers the taskbar, no resize frame).
/// It also swaps the window icon to the theme's (taskbar, Alt-Tab; the exe file keeps the light one: Windows has no per-theme exe icons) and colours the window border
/// (Windows 11 DWM attributes, a no-op on older Windows).
/// </summary>
public sealed partial class WindowFrame(Func<IntPtr> windowHandle, Action<string>? setIcon = null) : IWindowChrome   // setIcon: tests capture the choice
{
    /// <summary>The window's title (Photino's SetTitle), read live.</summary>
    public string Title
    {
        get
        {
            IntPtr h = windowHandle();
            if (!OperatingSystem.IsWindows() || h == IntPtr.Zero) return "Repo tasks";
            char[] text = new char[256];
            int length = GetWindowTextW(h, text, text.Length);
            return new string(text, 0, Math.Max(length, 0));
        }
    }

    public bool Maximized => OperatingSystem.IsWindows() && windowHandle() is var h && h != IntPtr.Zero && IsZoomed(h);

    public void Minimize() => Show(6);   // SW_MINIMIZE

    public void ToggleMaximize() => Show(Maximized ? 9 : 3);   // SW_RESTORE : SW_MAXIMIZE

    /// <summary>As Photino's Close: WM_CLOSE, so the window's closing handlers run.</summary>
    public void Close()
    {
        if (OperatingSystem.IsWindows() && windowHandle() is var h && h != IntPtr.Zero) PostMessageW(h, 0x0010, 0, 0);   // WM_CLOSE
    }

    public void Drag() => Pull(2);   // HTCAPTION

    public void Resize(WindowEdge edge) => Pull((int)edge);

    private void Show(int command)
    {
        if (OperatingSystem.IsWindows() && windowHandle() is var h && h != IntPtr.Zero) ShowWindow(h, command);
    }

    /// <summary>
    /// What a press on the native caption (or border) does: the web view's child window holds the mouse, so it is released and the press is posted to the top-level window
    /// as a non-client one at <paramref name="hit"/>; Windows then runs its own move or size loop until the button comes up. Posted, not sent: the loop runs from the message
    /// loop, not inside the page's event handler. Nothing happens when the button is already up again (the page's message came late): a loop would then follow the pointer.
    /// </summary>
    private void Pull(int hit)
    {
        IntPtr h = windowHandle();
        if (!OperatingSystem.IsWindows() || h == IntPtr.Zero || GetAsyncKeyState(GetSystemMetrics(23) != 0 ? 0x02 : 0x01) >= 0) return;   // SM_SWAPBUTTON: the primary button
        if (!GetCursorPos(out Point at)) return;
        ReleaseCapture();
        PostMessageW(h, 0x00A1, hit, (at.Y << 16) | (at.X & 0xFFFF));   // WM_NCLBUTTONDOWN, screen coordinates
    }

    private static readonly Dictionary<IntPtr, SubclassProc> Subclassed = [];   // the delegates the native windows call, kept alive
    private static readonly SubclassProc Procedure = WithoutCaption;

    /// <summary>
    /// Called once the native window exists, on its thread: the window's caption becomes client area. WM_NCCALCSIZE keeps what Windows computes for the left, right and bottom
    /// borders (invisible resize borders on Windows 10 and 11) and moves the client top back to the window's top; a maximised window, whose frame hangs off the screen,
    /// keeps its top frame's thickness out so the page starts on the screen. The page's title bar replaces the caption.
    /// </summary>
    public void RemoveCaption()
    {
        IntPtr h = windowHandle();
        if (!OperatingSystem.IsWindows() || h == IntPtr.Zero) return;
        lock (Subclassed)
        {
            if (Subclassed.ContainsKey(h)) return;
            Subclassed[h] = Procedure;
        }
        SetWindowSubclass(h, Marshal.GetFunctionPointerForDelegate(Procedure), 1, 0);
        const uint NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4, NoActivate = 0x10, FrameChanged = 0x20;
        SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, NoSize | NoMove | NoZOrder | NoActivate | FrameChanged);   // the frame is computed again, without the caption
        CreateButtonSink(h);
    }

    // ── #wi255 1.21: the window buttons answer the system's hit test ──────────────────────────────────────────────────────────────────────────────────────────────────
    // The web view's own child windows (another process's) cover the whole client area and take every mouse message, so the top-level window never sees a WM_NCHITTEST
    // over the page's buttons. An input sink, a child window of ours on top of the web view over just the three buttons, takes it instead: invisible (layered, no
    // redirection bitmap, so nothing is drawn) but hit-testable, it answers HTMINBUTTON / HTMAXBUTTON / HTCLOSE. Hovering HTMAXBUTTON is what brings the Windows 11
    // snap-layout flyout. The system then sends the sink the non-client mouse messages: a move lights the page's button (ButtonLit), a press arms it and the release over
    // the same button runs it (a press is not passed on: DefWindowProc would run the classic caption-button loop). The same pattern as Windows Terminal's drag-bar window.

    /// <summary>The hit-test answer for a point in the window's client area (device px): the button's code, or HTTRANSPARENT (-1) outside them or before they are placed.</summary>
    public static int HitTest(WindowButtons? buttons, int x, int y) => buttons?.At(x, y) is { } button ? (int)button : -1;

    public event Action<WindowButton?, bool>? ButtonLit;

    private WindowButtons? buttons;
    private IntPtr sink;
    private readonly ButtonPress press = new();
    private int lit;              // the hit code the pointer is over (0: none)
    private const string SinkClass = "RepoTasksWindowButtons";
    private static bool sinkClassRegistered;

    public void PlaceButtons(WindowButtons placed)
    {
        buttons = placed;
        if (!OperatingSystem.IsWindows() || sink == IntPtr.Zero) return;
        ButtonBox b = placed.Bounds;
        const uint NoActivate = 0x10, ShowWindow = 0x40, AsyncWindowPos = 0x4000;
        SetWindowPos(sink, IntPtr.Zero /* HWND_TOP: above the web view */, b.X, b.Y, b.Width, b.Height, NoActivate | ShowWindow | AsyncWindowPos);
    }

    private void CreateButtonSink(IntPtr host)
    {
        if (sink != IntPtr.Zero) return;
        IntPtr instance = GetModuleHandleW(null);
        lock (Subclassed)
        {
            if (!sinkClassRegistered)
            {
                WndClassEx cls = new()
                {
                    Size = (uint)Marshal.SizeOf<WndClassEx>(), Procedure = Marshal.GetFunctionPointerForDelegate<WndProc>(SharedSinkProcedure), Instance = instance,
                    Cursor = LoadCursorW(IntPtr.Zero, 32512), ClassName = Marshal.StringToHGlobalUni(SinkClass),   // IDC_ARROW; the name lives as long as the class
                };
                sinkClassRegistered = RegisterClassExW(ref cls) != 0;
            }
        }
        const uint Layered = 0x80000, NoRedirectionBitmap = 0x200000, Child = 0x40000000, ClipSiblings = 0x04000000;
        sink = CreateWindowExW(Layered | NoRedirectionBitmap, SinkClass, null, Child | ClipSiblings, 0, 0, 0, 0, host, IntPtr.Zero, instance, IntPtr.Zero);
        if (sink == IntPtr.Zero) return;
        lock (Sinks) Sinks[sink] = this;
        SetLayeredWindowAttributes(sink, 0, 255, 2);   // LWA_ALPHA, opaque: a fully transparent layered window would let the mouse through
        if (buttons is { } known) PlaceButtons(known);
    }

    private static readonly Dictionary<IntPtr, WindowFrame> Sinks = [];
    private static readonly WndProc SharedSinkProcedure = (hwnd, message, wParam, lParam) =>
    {
        WindowFrame? frame;
        lock (Sinks) Sinks.TryGetValue(hwnd, out frame);
        return frame?.SinkMessage(hwnd, message, wParam, lParam) ?? DefWindowProcW(hwnd, message, wParam, lParam);
    };

    private IntPtr SinkMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        const uint NcHitTest = 0x0084, NcMouseMove = 0x00A0, NcLButtonDown = 0x00A1, NcLButtonUp = 0x00A2, NcLButtonDblClk = 0x00A3, NcMouseLeave = 0x02A2, NcDestroy = 0x0082;
        switch (message)
        {
            case NcHitTest:
                Point at = new() { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                ScreenToClient(GetParent(hwnd), ref at);
                return HitTest(buttons, at.X, at.Y);
            case NcMouseMove:
                if ((int)wParam != lit)
                {
                    lit = (int)wParam;
                    TrackMouseEvent mouse = new() { Size = (uint)Marshal.SizeOf<TrackMouseEvent>(), Flags = 0x2 | 0x10, Window = hwnd };   // TME_LEAVE | TME_NONCLIENT
                    TrackMouseEventNative(ref mouse);
                    Light();
                }
                break;   // DefWindowProc too: the system's own hover tracking (the snap flyout)
            case NcMouseLeave:
                lit = 0;
                press.Leave();
                Light();
                break;
            case NcLButtonDown or NcLButtonDblClk:
                press.Down((int)wParam);
                Light();
                return 0;
            case NcLButtonUp:
                WindowButton? run = press.Up((int)wParam);
                Light();
                if (run is { } button)   // as a caption button does: a system command to the window, posted so it runs after this message
                {
                    IntPtr host = GetParent(hwnd);
                    int command = button switch { WindowButton.Minimize => 0xF020, WindowButton.Maximize => IsZoomed(host) ? 0xF120 : 0xF030, _ => 0xF060 };   // SC_MINIMIZE, SC_RESTORE / SC_MAXIMIZE, SC_CLOSE
                    PostMessageW(host, 0x0112, command, 0);   // WM_SYSCOMMAND
                }
                return 0;
            case NcDestroy:
                lock (Sinks) Sinks.Remove(hwnd);
                sink = IntPtr.Zero;
                break;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void Light() => ButtonLit?.Invoke(lit != 0 && Enum.IsDefined((WindowButton)lit) ? (WindowButton)lit : null, press.Pressed);

    private static IntPtr WithoutCaption(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        const uint NcCalcSize = 0x0083, NcDestroy = 0x0082;
        if (message == NcCalcSize && wParam != 0)
        {
            int top = Marshal.ReadInt32(lParam, 4);   // NCCALCSIZE_PARAMS.rgrc[0].top: the window's top
            IntPtr result = DefSubclassProc(hwnd, message, wParam, lParam);
            if (IsZoomed(hwnd))
            {
                uint dpi = GetDpiForWindow(hwnd);
                top += GetSystemMetricsForDpi(33, dpi) + GetSystemMetricsForDpi(92, dpi);   // SM_CYSIZEFRAME + SM_CXPADDEDBORDER
            }
            Marshal.WriteInt32(lParam, 4, top);
            return result;
        }
        if (message == NcDestroy)
        {
            RemoveWindowSubclass(hwnd, Marshal.GetFunctionPointerForDelegate(Procedure), 1);
            lock (Subclassed) Subclassed.Remove(hwnd);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassEx
    {
        public uint Size, Style;
        public IntPtr Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background, MenuName, ClassName, SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEvent { public uint Size, Flags; public IntPtr Window; public uint HoverTime; }

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(ref WndClassEx cls);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style, int x, int y, int cx, int cy, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    [LibraryImport("user32.dll")]
    private static partial IntPtr LoadCursorW(IntPtr instance, nint name);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ScreenToClient(IntPtr hwnd, ref Point point);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetParent(IntPtr hwnd);

    [LibraryImport("user32.dll", EntryPoint = "TrackMouseEvent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TrackMouseEventNative(ref TrackMouseEvent track);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(IntPtr hwnd, IntPtr procedure, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(IntPtr hwnd, IntPtr procedure, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hwnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseCapture();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowTextW(IntPtr hwnd, [Out] char[] text, int max);

    /// <summary>File in wwwroot: the signature in ink on paper, or inverted on a dark title bar. It follows the caption's
    /// darkness, not the page's (Novita is a light page under a dark plum bar).</summary>
    public static string IconFor(Theme theme) => theme.DarkCaption ? "icon-dark.ico" : "icon.ico";

    /// <summary>"#rrggbb" → COLORREF 0x00BBGGRR.</summary>
    public static uint ToColorRef(string hex)
    {
        uint rgb = uint.Parse(hex.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
    }

    public void Apply(Theme theme)
    {
        string icon = Path.Combine(AppContext.BaseDirectory, "wwwroot", IconFor(theme));
        if (setIcon is not null) setIcon(icon);
        else if (OperatingSystem.IsWindows() && windowHandle() is var h && h != IntPtr.Zero)
        {
            SetIcon(h, icon);
            // No caption text or icon even for a moment before RemoveCaption takes the caption away; taskbar and Alt-Tab still show the title.
            WtaOptions bare = new() { Flags = NoDrawCaption | NoDrawIcon, Mask = NoDrawCaption | NoDrawIcon };
            SetWindowThemeAttribute(h, NonClient, ref bare, (uint)Marshal.SizeOf<WtaOptions>());
        }
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;   // caption colours need Windows 11
        IntPtr hwnd = windowHandle();
        if (hwnd == IntPtr.Zero) return;
        FrameColors c = theme.Frame;
        Set(hwnd, DarkMode, theme.DarkCaption ? 1u : 0u);
        Set(hwnd, CaptionColor, ToColorRef(c.Caption));
        Set(hwnd, TextColor, ToColorRef(c.Text));
        Set(hwnd, BorderColor, ToColorRef(c.Border));
    }

    // Set here rather than with Photino's SetIconFile, which only works before the window opens and sets a small icon too.
    private static void SetIcon(IntPtr hwnd, string path)
    {
        const uint ImageIcon = 1, LoadFromFile = 0x10, WmSetIcon = 0x80;
        IntPtr big = LoadImageW(IntPtr.Zero, path, ImageIcon, 32, 32, LoadFromFile);
        if (big != IntPtr.Zero) SendMessageW(hwnd, WmSetIcon, 1, big);   // ICON_BIG: taskbar, Alt-Tab
        // ICON_SMALL (title bar) is a fully transparent icon: with none set, Windows derives one from the big icon
        // when the window first shows, so clearing it doesn't stick.
        SendMessageW(hwnd, WmSetIcon, 0, Blank.Value);
    }

    private static readonly Lazy<IntPtr> Blank = new(() => CreateIcon(IntPtr.Zero, 16, 16, 1, 1,
        [.. Enumerable.Repeat((byte)0xFF, 32)], new byte[32]));   // AND mask all set + XOR all clear = see-through

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreateIcon(IntPtr instance, int width, int height, byte planes, byte bitsPerPixel, byte[] andBits, byte[] xorBits);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadImageW(IntPtr instance, string name, uint type, int cx, int cy, uint load);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SendMessageW(IntPtr hwnd, uint msg, nint wParam, IntPtr lParam);

    private const int NonClient = 1;                                // WTA_NONCLIENT
    private const uint NoDrawCaption = 0x1, NoDrawIcon = 0x2;      // WTNCA_*

    [StructLayout(LayoutKind.Sequential)]
    private struct WtaOptions { public uint Flags; public uint Mask; }

    [LibraryImport("uxtheme.dll")]
    private static partial int SetWindowThemeAttribute(IntPtr hwnd, int attribute, ref WtaOptions options, uint size);

    private const int DarkMode = 20, BorderColor = 34, CaptionColor = 35, TextColor = 36;   // DWMWINDOWATTRIBUTE

    private static void Set(IntPtr hwnd, int attribute, uint value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(uint));

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);
}
