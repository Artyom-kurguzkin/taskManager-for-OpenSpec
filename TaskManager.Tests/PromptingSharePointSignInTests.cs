using BoardSync.Storage;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// A project connected to SharePoint with no live sign-in session cannot sync: the app says so with a toast whose "Sign in" button opens the sign-in window and syncs again, once per host.
/// The session is a static of the storage providers, so the classes that set it share one collection (they never run side by side).
/// </summary>
[Collection("SharePointSession")]
public sealed class PromptingSharePointSignInTests : IDisposable
{
    private const string Site = "https://contoso.sharepoint.com/sites/Team";

    private readonly Func<string, HttpMessageHandler?>? before = StorageProviders.SharePointSession;
    private readonly DemoRepo repo = new();
    private readonly string data = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly UiService ui = new() { ToastLifetime = Timeout.InfiniteTimeSpan };
    private readonly BoardStorageSettings storage;
    private readonly BoardSyncService sync;

    public PromptingSharePointSignInTests()
    {
        StorageProviders.SharePointSession = _ => null;   // no session yet
        storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
        SyncSetup setup = new(TimeSpan.FromMinutes(2)) { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero };
        sync = new(storage, ui, setup, new SettingsStore(Path.Combine(data, "settings.json")));
        Assert.True(storage.Connect(repo.Path, "sharepoint").Success);
        Assert.True(storage.SetValue(repo.Path, "site", Site).Success);
        Assert.True(storage.SetValue(repo.Path, "folder", "/sites/Team/Shared Documents/rtm").Success);
    }

    public void Dispose()
    {
        StorageProviders.SharePointSession = before;
        sync.Dispose();
        repo.Dispose();
        try { Directory.Delete(data, true); } catch (IOException) { }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static async Task Until(Func<bool> condition)
    {
        DateTime end = DateTime.UtcNow + Wait;
        while (!condition()) { Assert.True(DateTime.UtcNow < end, "timed out"); await Task.Delay(10); }
    }

    [Fact(DisplayName = "A SharePoint project with no session gets a warning toast with a Sign in button, once however often it syncs")]
    public async Task AToastAsksToSignIn()
    {
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);
        await sync.SyncNow(repo.Path);

        Toast toast = Assert.Single(ui.Toasts, t => t.ActionLabel == "Sign in");
        Assert.Equal(ToastKind.Warning, toast.Kind);
        Assert.Contains("contoso.sharepoint.com", toast.Text);
    }

    [Fact(DisplayName = "The Sign in button opens the sign-in for the project's site")]
    public async Task TheButtonSignsIn()
    {
        string? asked = null;
        sync.SignIn = site => { asked = site; return Task.CompletedTask; };
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);

        Toast toast = Assert.Single(ui.Toasts, t => t.ActionLabel == "Sign in");
        toast.OnAction!();
        await Until(() => asked is not null);

        Assert.Equal(storage.SignInSite(repo.Path), asked);
        Assert.Equal("contoso.sharepoint.com", new Uri(asked!).Host);
    }

    [Fact(DisplayName = "No sign-in is asked for while there is a session, or when the project is not connected to SharePoint")]
    public void NoSignInWithASession()
    {
        Assert.NotNull(storage.SignInSite(repo.Path));
        StorageProviders.SharePointSession = _ => new HttpClientHandler();
        Assert.Null(storage.SignInSite(repo.Path));

        StorageProviders.SharePointSession = _ => null;
        Assert.True(storage.Connect(repo.Path, "folder").Success);
        Assert.Null(storage.SignInSite(repo.Path));
    }
}
