using Microsoft.AspNetCore.Components.Web;

namespace TaskManager.AppState;

/// <summary>
/// #wi257 1.3: the keyboard shortcuts the user can change. Every action has an id, a label for the Settings page and a default chord; <see cref="AppSettings.Shortcuts"/> keeps only
/// what differs. A chord is the modifiers in a fixed order (Ctrl, Alt, Shift, Win) and the key by its physical name (KeyN → N, Comma → ",", ArrowLeft → Left), joined with +,
/// so other keyboard layouts work; app.js builds the same string from a keydown (its default table is kept in step with <see cref="Defaults"/>; a test checks).
/// </summary>
public static class Shortcuts
{
    public static readonly IReadOnlyList<(string Id, string Label, string Chord)> Defaults =
    [
        ("open-palette", "Open a pane beside this one", "Alt+\\"),
        ("open-window", "Open a new window", "Alt+Win+\\"),
        ("close-pane", "Close the pane", "Ctrl+W"),
        ("swap-pane-left", "Move the pane left", "Ctrl+Alt+Left"),
        ("swap-pane-right", "Move the pane right", "Ctrl+Alt+Right"),
        ("track-pane-left", "Track the pane on the left", "Ctrl+Shift+Left"),
        ("track-pane-right", "Track the pane on the right", "Ctrl+Shift+Right"),
        ("toggle-menu", "Fold or expand the side menu", "Ctrl+Shift+,"),
        ("toggle-right-menu", "Show or hide the right menu", "Ctrl+Shift+."),
        ("new-entry", "Add entry / New work item", "Ctrl+N"),
        ("next-tab", "Next tab of the page", "Ctrl+Tab"),
        ("previous-tab", "Previous tab of the page", "Ctrl+Shift+Tab"),
        ("grow-panel", "Widen the panel holding the focus", "Alt+]"),
        ("shrink-panel", "Narrow the panel holding the focus", "Alt+["),
        ("hints", "Show keyboard hints", "F"),
        ("zoom-in", "Zoom in the pane or menu under the mouse", "Ctrl+="),
        ("zoom-out", "Zoom out the pane or menu under the mouse", "Ctrl+-"),
        ("zoom-reset", "Reset the zoom of the pane or menu under the mouse", "Ctrl+0"),
    ];

    public static string Default(string id) => Defaults.First(d => d.Id == id).Chord;

    /// <summary>The action's chord as set: the user's, else the default.</summary>
    public static string Of(AppSettings settings, string id) => settings.Shortcuts?.GetValueOrDefault(id) ?? Default(id);

    /// <summary>Every action's chord, the map the script matches keys against (rtm.setShortcuts).</summary>
    public static IReadOnlyDictionary<string, string> Map(AppSettings settings) => Defaults.ToDictionary(d => d.Id, d => Of(settings, d.Id));

    /// <summary>The chord as the app writes it: Ctrl+Shift+, is Ctrl+Shift+&lt; and Ctrl+Shift+. is Ctrl+Shift+&gt;, as on the keys.</summary>
    public static string Show(string chord)
    {
        if (!chord.Contains("Shift+")) return chord;
        return chord.EndsWith("+,") ? chord[..^1] + "<" : chord.EndsWith("+.") ? chord[..^1] + ">" : chord;
    }

    private static readonly Dictionary<string, string> Names = new()
    {
        ["Comma"] = ",", ["Period"] = ".", ["Slash"] = "/", ["Backslash"] = "\\", ["BracketLeft"] = "[", ["BracketRight"] = "]",
        ["Semicolon"] = ";", ["Quote"] = "'", ["Backquote"] = "`", ["Minus"] = "-", ["Equal"] = "=",
    };

    /// <summary>The chord a key press makes, or null for a modifier pressed alone (the chord waits for its key).</summary>
    public static string? Chord(KeyboardEventArgs e)
    {
        string code = e.Code ?? "";
        if (code.Length == 0 || code.StartsWith("Control") || code.StartsWith("Shift") || code.StartsWith("Alt") || code.StartsWith("Meta")) return null;
        string key = code.StartsWith("Key") ? code[3..] : code.StartsWith("Digit") ? code[5..] : code.StartsWith("Arrow") ? code[5..] : Names.GetValueOrDefault(code) ?? code;
        return (e.CtrlKey ? "Ctrl+" : "") + (e.AltKey ? "Alt+" : "") + (e.ShiftKey ? "Shift+" : "") + (e.MetaKey ? "Win+" : "") + key;
    }
}
