using TaskManager.Helpers;

namespace TaskManager.Tests.Fakes;

/// <summary>The window behind the app's own title bar (#wi255 1.20): records what the bar asked of it.</summary>
public sealed class FakeWindowChrome(string title = "Repo tasks") : IWindowChrome
{
    public List<string> Calls { get; } = [];
    public string Title => title;
    public bool Maximized { get; set; }
    public void Minimize() => Calls.Add("minimize");
    public void ToggleMaximize() { Calls.Add("toggle-maximize"); Maximized = !Maximized; }
    public void Close() => Calls.Add("close");
    public void Drag() => Calls.Add("drag");
    public void Resize(WindowEdge edge) => Calls.Add("resize " + edge);
    public List<WindowButtons> Placed { get; } = [];
    public void PlaceButtons(WindowButtons buttons) => Placed.Add(buttons);
    public event Action<WindowButton?, bool>? ButtonLit;
    /// <summary>As the window's input sink does when the pointer moves over, presses or leaves a button.</summary>
    public void Light(WindowButton? button, bool pressed) => ButtonLit?.Invoke(button, pressed);
}
