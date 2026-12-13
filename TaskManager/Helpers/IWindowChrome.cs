namespace TaskManager.Helpers;

/// <summary>The edges of the window the page's title bar pulls on (Windows hit-test codes); left, right and bottom stay the window's own resize borders.</summary>
public enum WindowEdge { Top = 12, TopLeft = 13, TopRight = 14 }

/// <summary>The title bar's window buttons, as their Windows hit-test codes (HTMINBUTTON, HTMAXBUTTON, HTCLOSE).</summary>
public enum WindowButton { Minimize = 8, Maximize = 9, Close = 20 }

/// <summary>A rectangle in device pixels of the window's client area (which starts at the window's top: <see cref="WindowFrame"/> removed the caption).</summary>
public readonly record struct ButtonBox(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>#wi255 1.21: where the bar drew its three window buttons, so the window can answer the system's hit test there (the snap-layout flyout over maximise).</summary>
public sealed record WindowButtons(ButtonBox Minimize, ButtonBox Maximize, ButtonBox Close)
{
    public WindowButton? At(int x, int y) =>
        Minimize.Contains(x, y) ? WindowButton.Minimize : Maximize.Contains(x, y) ? WindowButton.Maximize : Close.Contains(x, y) ? WindowButton.Close : null;

    /// <summary>The smallest rectangle around the three.</summary>
    public ButtonBox Bounds
    {
        get
        {
            ButtonBox[] all = [Minimize, Maximize, Close];
            int left = all.Min(b => b.X), top = all.Min(b => b.Y);
            return new ButtonBox(left, top, all.Max(b => b.X + b.Width) - left, all.Max(b => b.Y + b.Height) - top);
        }
    }

    /// <summary>From the page's CSS-pixel rectangles ([left, top, width, height] of minimise, maximise, close) and its devicePixelRatio; null unless there are three.</summary>
    public static WindowButtons? FromPage(double[][] boxes, double scale)
    {
        if (boxes is not { Length: 3 } || boxes.Any(b => b is not { Length: 4 }) || scale <= 0) return null;
        ButtonBox Box(double[] b)
        {
            int left = (int)Math.Round(b[0] * scale), top = (int)Math.Round(b[1] * scale);
            return new ButtonBox(left, top, (int)Math.Round((b[0] + b[2]) * scale) - left, (int)Math.Round((b[1] + b[3]) * scale) - top);
        }
        return new WindowButtons(Box(boxes[0]), Box(boxes[1]), Box(boxes[2]));
    }
}

/// <summary>
/// A press on a window button the system reports (WM_NCLBUTTONDOWN / UP with the button's hit code): as a native caption button, it acts when released over the button it was
/// pressed on, and leaving the buttons drops the press.
/// </summary>
public sealed class ButtonPress
{
    private int pressed;

    /// <summary>Always null: a press only arms the button.</summary>
    public WindowButton? Down(int hit)
    {
        pressed = Enum.IsDefined((WindowButton)hit) ? hit : 0;
        return null;
    }

    /// <summary>The button to run, when released over the one pressed.</summary>
    public WindowButton? Up(int hit)
    {
        int was = pressed;
        pressed = 0;
        return was != 0 && was == hit ? (WindowButton)hit : null;
    }

    public void Leave() => pressed = 0;

    public bool Pressed => pressed != 0;
}

/// <summary>
/// #wi255 1.20: the window behind the app's own window buttons (MainLayout's <c>.win-buttons</c>; #wi266: no title bar, a grip moves it). The desktop host's <see cref="WindowFrame"/> implements it on the native window;
/// tests use a fake. Absent (no desktop window), the bar draws no window buttons.
/// </summary>
public interface IWindowChrome
{
    /// <summary>The window's title, as the taskbar and Alt-Tab show it.</summary>
    string Title { get; }
    bool Maximized { get; }
    void Minimize();
    /// <summary>Maximises the window, or restores it when it is maximised.</summary>
    void ToggleMaximize();
    void Close();
    /// <summary>Moves the window with the pointer while the left button is held, as dragging a native title bar does (snap included).</summary>
    void Drag();
    /// <summary>Resizes the window from <paramref name="edge"/> while the left button is held.</summary>
    void Resize(WindowEdge edge);
    /// <summary>#wi255 1.21: the bar's window buttons moved (app.js reports them on layout and resize); the window answers the system's hit test over them from now on.</summary>
    void PlaceButtons(WindowButtons buttons);
    /// <summary>The pointer is over a window button (null: over none), pressed or not: the system, not the page, gets the mouse there, so the page lights the button.</summary>
    event Action<WindowButton?, bool>? ButtonLit;
}
