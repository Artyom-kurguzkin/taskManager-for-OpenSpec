using TaskManager.AppState;

namespace TaskManager.Tests;

/// <summary>#wi239: the side menu and the right panel keep the width the user dragged them to. (The drag and the Alt+[ / Alt+] keys are script; they are checked in the real app.)</summary>
public sealed class ResizingPanelsTests
{
    private readonly string file = Path.Combine(Path.GetTempPath(), "rtm-panels-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact(DisplayName = "Menu and right panel widths survive a settings round trip")]
    public void WidthsRoundTrip()
    {
        SettingsStore store = new(file);
        Assert.Equal((null, null), (store.MenuWidth, store.RightPanelWidth));   // nothing saved: the defaults apply

        store.SavePanelWidths(300, 420);
        SettingsStore reopened = new(file);

        Assert.Equal((300, 420), (reopened.MenuWidth, reopened.RightPanelWidth));

        reopened.SavePanelWidths(null, 420);   // the menu was reset by a double click
        Assert.Equal((null, 420), (new SettingsStore(file).MenuWidth, new SettingsStore(file).RightPanelWidth));
        File.Delete(file);
    }

    [Fact(DisplayName = "A saved width outside the limits is brought inside them")]
    public void WidthsAreClamped()
    {
        File.WriteAllText(file, """{ "MenuWidth": 9000, "RightPanelWidth": 20 }""");
        SettingsStore store = new(file);

        Assert.Equal((PanelWidths.MenuMax, PanelWidths.RightMin), (store.MenuWidth, store.RightPanelWidth));

        store.SavePanelWidths(5, 5000);
        Assert.Equal((PanelWidths.MenuMin, PanelWidths.RightMax), (new SettingsStore(file).MenuWidth, new SettingsStore(file).RightPanelWidth));
        File.Delete(file);
    }
}
