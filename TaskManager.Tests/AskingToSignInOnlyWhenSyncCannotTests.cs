using BoardSync.PublicDTOs;
using BoardSync.Storage;
using OpenSpecStore;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi272: the "Sign in to SharePoint" toast is for when the board cannot sync, not for every start. A session kept from an earlier run is tried first: when SharePoint takes it, nobody is asked
/// anything; when SharePoint refuses it (an expired sign-in), the session is dropped and the toast asks to sign in, in place of a "sync failed" toast.
/// </summary>
[Collection("SharePointSession")]
public sealed class AskingToSignInOnlyWhenSyncCannotTests : IDisposable
{
    private readonly Func<string, HttpMessageHandler?>? before = StorageProviders.SharePointSession;
    private readonly DemoRepo repo = new();
    private readonly string data = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly UiService ui = new() { ToastLifetime = Timeout.InfiniteTimeSpan };
    private readonly FakeSharePoint sharePoint = new();
    private readonly BoardStorageSettings storage;
    private readonly BoardSyncService sync;
    private HttpMessageHandler? session;
    private readonly List<string> forgotten = [];

    public AskingToSignInOnlyWhenSyncCannotTests()
    {
        session = sharePoint;   // a session kept from an earlier run, rebuilt at start
        StorageProviders.SharePointSession = _ => session;
        storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
        SyncSetup setup = new(TimeSpan.FromMinutes(2)) { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero };
        sync = new(storage, ui, setup, new SettingsStore(Path.Combine(data, "settings.json")))
        {
            SessionExpired = site => { forgotten.Add(site); session = null; },   // as the app does: SharePointSignIn.Forget
            InProject = (root, work) => { using (OpenSpecStoreApi.InRepo(root)) work(); },   // as the workspace does: a pass's board commands run inside the project
        };
        Assert.True(storage.Connect(repo.Path, "sharepoint").Success);
        Assert.True(storage.SetValue(repo.Path, "site", FakeSharePoint.Site).Success);
        Assert.True(storage.SetValue(repo.Path, "folder", FakeSharePoint.Folder).Success);
    }

    public void Dispose()
    {
        StorageProviders.SharePointSession = before;
        sync.Dispose();
        repo.Dispose();
        try { Directory.Delete(data, true); } catch (IOException) { }
    }

    private IEnumerable<Toast> SignInToasts => ui.Toasts.Where(t => t.ActionLabel == "Sign in");

    [Fact(DisplayName = "A kept session that SharePoint takes syncs at start with no Sign in toast")]
    public async Task KeptSessionSyncsQuietly()
    {
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);
        SyncReport? report = await sync.SyncNow(repo.Path);

        Assert.NotNull(report);
        Assert.NotEqual(SyncOutcome.Failed, report.Outcome);
        Assert.Empty(SignInToasts);
        Assert.Empty(forgotten);
    }

    [Fact(DisplayName = "A kept session that SharePoint refuses is dropped and the Sign in toast replaces the sync-failed one, once")]
    public async Task RefusedSessionAsksToSignIn()
    {
        sharePoint.RedirectEverything = true;   // what an expired sign-in does: SharePoint sends the request to the login page

        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);
        await sync.SyncNow(repo.Path);          // the next pass has no session at all: still one toast

        Toast toast = Assert.Single(SignInToasts);
        Assert.Contains("example.sharepoint.com", toast.Text);
        Assert.DoesNotContain(ui.Toasts, t => t.Text.StartsWith("Sync failed", StringComparison.Ordinal));
        Assert.Equal([FakeSharePoint.Site], forgotten);
    }

    [Fact(DisplayName = "After a refused session works again, a later refusal asks to sign in again")]
    public async Task ReArmsAfterASync()
    {
        sharePoint.RedirectEverything = true;
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);
        Assert.Single(SignInToasts);

        sharePoint.RedirectEverything = false;   // signed in again (here: in Settings, not through the toast)
        session = sharePoint;
        SyncReport? ok = await sync.SyncNow(repo.Path);
        Assert.NotEqual(SyncOutcome.Failed, ok!.Outcome);

        sharePoint.RedirectEverything = true;    // and it expires again
        await sync.SyncNow(repo.Path);
        Assert.Equal(2, SignInToasts.Count());
    }

    [Fact(DisplayName = "SharePoint out of reach is a failed sync, not a reason to ask for a sign-in")]
    public async Task OfflineIsNotASignInProblem()
    {
        sharePoint.OfflineMode = true;
        await sync.Attach(repo.Path);
        await sync.LastPass(repo.Path);

        Assert.Empty(SignInToasts);
        Assert.Empty(forgotten);
        Assert.Contains(ui.Toasts, t => t.Text.StartsWith("Sync failed", StringComparison.Ordinal));
    }
}
