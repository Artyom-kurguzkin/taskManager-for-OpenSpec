using System.Net;
using TaskManager.AppState;

namespace TaskManager.Tests;

/// <summary>
/// #wi272: a SharePoint sign-in is kept on this computer, so a restart reuses it the way a browser does, and the user is asked to sign in only when there is no session or SharePoint refuses it.
/// A "restart" here is a second <see cref="SharePointSignIn"/> on the same data folder, which has nothing in memory.
/// </summary>
public sealed class KeepingTheSharePointSignInTests : IDisposable
{
    private const string Contoso = "https://contoso.sharepoint.com/sites/Team";
    private const string Fabrikam = "https://fabrikam.sharepoint.com/sites/Team";

    private readonly string data = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        try { Directory.Delete(data, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private SharePointSignIn App(Func<Uri, IReadOnlyList<SessionCookie>>? dialog = null) => new(new SharePointSessionStore(data))
    {
        RunDialog = (site, _) => Task.FromResult(dialog?.Invoke(site) ?? throw new InvalidOperationException("The sign-in window opened.")),
    };

    private static IReadOnlyList<SessionCookie> Signed(Uri site) => [new("FedAuth", "fed-" + site.Host, site.Host), new("rtFa", "rtfa-" + site.Host, ".sharepoint.com")];

    [Fact(DisplayName = "A sign-in survives a restart: the next run syncs with the kept session and opens no window")]
    public async Task SignInSurvivesARestart()
    {
        await App(Signed).SignInAsync(Contoso);

        SharePointSignIn restarted = App();   // its dialog throws: no window may open
        HttpMessageHandler? handler = restarted.TryGetHandler(Contoso);

        SocketsHttpHandler sockets = Assert.IsType<SocketsHttpHandler>(handler);
        CookieCollection cookies = sockets.CookieContainer.GetCookies(new Uri(Contoso));
        Assert.Equal("fed-contoso.sharepoint.com", cookies["FedAuth"]?.Value);
        Assert.Equal("rtfa-contoso.sharepoint.com", cookies["rtFa"]?.Value);
        Assert.Same(handler, await restarted.SignInAsync(Contoso));   // a sign-in that is not forced reuses it too
    }

    [Fact(DisplayName = "With no sign-in kept, a restart has no session, so the app asks to sign in")]
    public void NothingKeptNothingRestored() => Assert.Null(App().TryGetHandler(Contoso));

    [Fact(DisplayName = "Kept sessions are per tenant host: one tenant's sign-in never opens another's")]
    public async Task KeptPerHost()
    {
        await App(Signed).SignInAsync(Contoso);

        SharePointSignIn restarted = App();
        Assert.NotNull(restarted.TryGetHandler(Contoso));
        Assert.Null(restarted.TryGetHandler(Fabrikam));
    }

    [Fact(DisplayName = "Only the site host's cookies are kept: another tenant's cookies from the same window are not written")]
    public async Task OnlyTheHostsCookiesAreKept()
    {
        await App(site => [.. Signed(site), new("FedAuth", "theirs", "fabrikam.sharepoint.com")]).SignInAsync(Contoso);

        IReadOnlyList<SessionCookie> kept = Assert.IsAssignableFrom<IReadOnlyList<SessionCookie>>(new SharePointSessionStore(data).Load("contoso.sharepoint.com"));
        Assert.DoesNotContain(kept, c => c.Value == "theirs");
        Assert.Null(new SharePointSessionStore(data).Load("fabrikam.sharepoint.com"));
    }

    [Fact(DisplayName = "Forget (sign out, or SharePoint refused the session) drops the kept session too, so the next run asks to sign in")]
    public async Task ForgetDropsTheKeptSession()
    {
        SharePointSignIn app = App(Signed);
        await app.SignInAsync(Contoso);
        await app.SignInAsync(Fabrikam);

        app.Forget(Contoso);

        SharePointSignIn restarted = App();
        Assert.Null(restarted.TryGetHandler(Contoso));
        Assert.NotNull(restarted.TryGetHandler(Fabrikam));   // the other tenant's session stays
        Assert.False(restarted.HasSession(Contoso));
    }

    [Fact(DisplayName = "A kept session whose cookies have all reached their end date counts as none; cookies with no end date are kept")]
    public void EndedCookiesAreDropped()
    {
        DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        SharePointSessionStore store = new(data, () => now);
        store.Save("contoso.sharepoint.com", [new("FedAuth", "v", "contoso.sharepoint.com", now.AddHours(1)), new("rtFa", "r", ".sharepoint.com")]);
        store.Save("fabrikam.sharepoint.com", [new("FedAuth", "v", "fabrikam.sharepoint.com", now.AddHours(1))]);

        SharePointSessionStore later = new(data, () => now.AddHours(2));
        IReadOnlyList<SessionCookie> contoso = Assert.IsAssignableFrom<IReadOnlyList<SessionCookie>>(later.Load("contoso.sharepoint.com"));
        Assert.Equal(["rtFa"], contoso.Select(c => c.Name));      // the session cookie with no end date stays: SharePoint decides whether it is still good
        Assert.Null(later.Load("fabrikam.sharepoint.com"));        // nothing left of it
    }

    [Fact(DisplayName = "A kept-sessions file that cannot be read counts as no session and never throws")]
    public void UnreadableFileIsNoSession()
    {
        SharePointSessionStore store = new(data);
        Directory.CreateDirectory(data);
        File.WriteAllText(store.File, "{ not json");
        Assert.Null(store.Load("contoso.sharepoint.com"));

        File.WriteAllText(store.File, """{"contoso.sharepoint.com":"dpapi:bm90LXJlYWxseS1zZWFsZWQ="}""");   // sealed by another user or computer
        Assert.Null(store.Load("contoso.sharepoint.com"));

        store.Save("contoso.sharepoint.com", [new("FedAuth", "v", "contoso.sharepoint.com")]);   // and a sign-in still writes over it
        Assert.NotNull(store.Load("contoso.sharepoint.com"));
    }

    [Fact(DisplayName = "The kept session is not stored as plain text on Windows")]
    public void SealedOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;   // DPAPI sealing is Windows only
        SharePointSessionStore store = new(data);
        store.Save("contoso.sharepoint.com", [new("FedAuth", "very-secret-fedauth", "contoso.sharepoint.com")]);
        Assert.DoesNotContain("very-secret-fedauth", File.ReadAllText(store.File));
    }
}
