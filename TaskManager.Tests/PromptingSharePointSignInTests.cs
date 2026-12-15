using BoardSync.Storage;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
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
        TaskCompletionSource<string> signedIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.SignIn = site => { signedIn.TrySetResult(site); return Task.CompletedTask; };
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);

        Toast toast = Assert.Single(ui.Toasts, t => t.ActionLabel == "Sign in");
        toast.OnAction!();
        string asked = await signedIn.Task;   // the sign-in is asked for: the signal, not a look at it every few milliseconds

        Assert.Equal(storage.SignInSite(repo.Path), asked);
        Assert.Equal("contoso.sharepoint.com", new Uri(asked).Host);
    }

    // #wi272 1.9 (n1151): the toast stays until the user closes it
    [Fact(DisplayName = "The Sign in toast never times out, and its x closes it without signing in")]
    public async Task TheToastStaysUntilClosed()
    {
        UiService timed = new() { ToastLifetime = TimeSpan.FromMilliseconds(20) };   // a plain toast goes in 20 ms
        timed.ToastSticky("Sign in to SharePoint (x) to keep this board in sync.", ToastKind.Warning, "Sign in", () => throw new InvalidOperationException("closing must not sign in"));
        timed.Toast("plain");
        Toast sticky = Assert.Single(timed.Toasts, t => t.Sticky);

        for (int i = 0; i < 200 && timed.Toasts.Any(t => t.Text == "plain"); i++) await Task.Delay(25);   // the plain one expired: the clock did run
        Assert.DoesNotContain(timed.Toasts, t => t.Text == "plain");
        await Task.Delay(100);   // five lifetimes more
        Assert.Contains(sticky, timed.Toasts);

        timed.Dismiss(sticky);
        Assert.Empty(timed.Toasts);
    }

    [Fact(DisplayName = "The Sign in toast draws its Sign in button and a close x, and the x removes it")]
    public async Task TheToastDrawsAClose()
    {
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(ui);
        ui.ToastSticky("Sign in to SharePoint (contoso) to keep this board in sync.", ToastKind.Warning, "Sign in", () => { });
        IRenderedComponent<TaskManager.Components.Shared.Overlays> overlays = ctx.Render<TaskManager.Components.Shared.Overlays>();
        Assert.Equal("Sign in", overlays.Find(".toast .toast-action").TextContent.Trim());

        await overlays.InvokeAsync(() => overlays.Find(".toast .toast-close").Click());
        Assert.Empty(ui.Toasts);
        overlays.WaitForAssertion(() => Assert.Empty(overlays.FindAll(".toast")));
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
