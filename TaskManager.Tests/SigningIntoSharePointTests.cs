using System.Net;
using BoardSync.PublicDTOs;
using BoardSync.Storage;
using TaskManager.AppState;

namespace TaskManager.Tests;

/// <summary>
/// #wi272 Stage 2 &amp; 3: the SharePoint sign-in's pure parts and the provider descriptor. The native web dialog itself (Avalonia) is the owner's hands-on check; everything here runs with no window and no
/// network — the cookie → handler assembly and host-keying through <see cref="SharePointSignIn.BuildHandler"/>, the per-host caching through a faked dialog, and the provider's rules and <c>Open</c>.
/// </summary>
[Collection("SharePointSession")]
public sealed class SigningIntoSharePointTests
{
    private static readonly Uri Contoso = new("https://contoso.sharepoint.com/sites/Team");

    private static CookieCollection CookiesFor(SocketsHttpHandler handler, Uri uri) => handler.CookieContainer!.GetCookies(uri);

    // ── the pure cookie → handler assembly, host-keyed ──────────────────────────────────────────────────────────────────────────────────────

    [Fact(DisplayName = "The site host's FedAuth and rtFa land in the built handler's cookie container for that site")]
    public void RightHostCookiesLand()
    {
        SocketsHttpHandler handler = SharePointSignIn.BuildHandler(
            [("FedAuth", "fed-value", "contoso.sharepoint.com"), ("rtFa", "rtfa-value", ".sharepoint.com")], Contoso);

        CookieCollection cookies = CookiesFor(handler, Contoso);
        Assert.Equal("fed-value", cookies["FedAuth"]?.Value);
        Assert.Equal("rtfa-value", cookies["rtFa"]?.Value);
        Assert.True(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact(DisplayName = "A different tenant host's cookies never appear in a handler built for this site")]
    public void OtherHostCookiesDoNotLeak()
    {
        SocketsHttpHandler handler = SharePointSignIn.BuildHandler(
        [
            ("FedAuth", "mine", "contoso.sharepoint.com"),
            ("FedAuth", "theirs", "fabrikam.sharepoint.com"),   // another tenant signed in in the same jar
            ("rtFa", "theirs-rtfa", "fabrikam.sharepoint.com"),
        ], Contoso);

        CookieCollection cookies = CookiesFor(handler, Contoso);
        Assert.Equal("mine", cookies["FedAuth"]?.Value);
        Assert.DoesNotContain(cookies.Cast<Cookie>(), c => c.Value is "theirs" or "theirs-rtfa");
        // And nothing at all is scoped to the other tenant's host.
        Assert.Empty(CookiesFor(handler, new Uri("https://fabrikam.sharepoint.com/")).Cast<Cookie>());
    }

    [Theory(DisplayName = "A cookie domain covers a host when it is the host or a parent domain")]
    [InlineData("contoso.sharepoint.com", "contoso.sharepoint.com", true)]
    [InlineData(".sharepoint.com", "contoso.sharepoint.com", true)]
    [InlineData("sharepoint.com", "contoso.sharepoint.com", true)]
    [InlineData("fabrikam.sharepoint.com", "contoso.sharepoint.com", false)]
    [InlineData("evil.com", "contoso.sharepoint.com", false)]
    public void DomainMatching(string cookieDomain, string host, bool matches) =>
        Assert.Equal(matches, SharePointSignIn.DomainMatches(cookieDomain, host));

    // ── per-host caching, with the dialog faked ─────────────────────────────────────────────────────────────────────────────────────────────

    [Fact(DisplayName = "A sign-in is cached per tenant host: a second project on the same host reuses it, another host signs in again")]
    public async Task HandlersAreCachedPerHost()
    {
        int dialogs = 0;
        SharePointSignIn signIn = new()
        {
            RunDialog = (site, _) =>
            {
                dialogs++;
                return Task.FromResult<HttpMessageHandler>(SharePointSignIn.BuildHandler([("FedAuth", "v-" + site.Host, site.Host)], site));
            },
        };

        HttpMessageHandler first = await signIn.SignInAsync("https://contoso.sharepoint.com/sites/Team");
        HttpMessageHandler again = await signIn.SignInAsync("https://contoso.sharepoint.com/sites/Other");   // same host, different site path
        HttpMessageHandler other = await signIn.SignInAsync("https://fabrikam.sharepoint.com/sites/Team");

        Assert.Same(first, again);
        Assert.NotSame(first, other);
        Assert.Equal(2, dialogs);   // one per host, not per call
        Assert.Same(first, signIn.TryGetHandler("https://contoso.sharepoint.com/sites/Anything"));
        Assert.Null(signIn.TryGetHandler("https://unknown.sharepoint.com/sites/Team"));
    }

    [Fact(DisplayName = "Forget drops a host's cached session, so Open asks to sign in again")]
    public async Task ForgetDropsTheSession()
    {
        SharePointSignIn signIn = new() { RunDialog = (site, _) => Task.FromResult<HttpMessageHandler>(SharePointSignIn.BuildHandler([("FedAuth", "v", site.Host)], site)) };
        await signIn.SignInAsync("https://contoso.sharepoint.com/sites/Team");
        Assert.NotNull(signIn.TryGetHandler("https://contoso.sharepoint.com/sites/Team"));

        signIn.Forget("https://contoso.sharepoint.com/sites/Team");
        Assert.Null(signIn.TryGetHandler("https://contoso.sharepoint.com/sites/Team"));
    }

    [Fact(DisplayName = "A forced sign-in opens the window again even when a session is cached")]
    public async Task ForceInteractiveReopens()
    {
        int dialogs = 0;
        SharePointSignIn signIn = new() { RunDialog = (site, _) => { dialogs++; return Task.FromResult<HttpMessageHandler>(SharePointSignIn.BuildHandler([("FedAuth", "v", site.Host)], site)); } };
        await signIn.SignInAsync("https://contoso.sharepoint.com/sites/Team");
        await signIn.SignInAsync("https://contoso.sharepoint.com/sites/Team", forceInteractive: true);
        Assert.Equal(2, dialogs);
    }

    // ── the provider descriptor and its rules (mirroring the S3 provider) ───────────────────────────────────────────────────────────────────

    [Fact(DisplayName = "The SharePoint provider is one of the built-in providers, with a site and a folder field and no secret")]
    public void ProviderShape()
    {
        StorageProvider p = Assert.Single(StorageProviders.Builtin, x => x.Id == "sharepoint");
        Assert.Equal(["site", "folder"], p.Fields.Select(f => f.Key));
        Assert.DoesNotContain(p.Fields, f => f.Secret);          // no key or password: the sign-in is the session, not a stored secret
        Assert.DoesNotContain(p.Fields, f => f.OnThisComputer);  // the site and folder live in the repository, like the S3 endpoint and bucket
    }

    [Theory(DisplayName = "The SharePoint address rules accept a good site and folder and reject a bad one")]
    [InlineData("https://contoso.sharepoint.com/sites/Team", "/sites/Team/Shared Documents/rtm", true)]
    [InlineData("http://contoso.sharepoint.com/sites/Team", "/sites/Team/x", false)]      // plain http
    [InlineData("https://user:pw@contoso.sharepoint.com/sites/Team", "/x", false)]        // userinfo
    [InlineData("https://contoso.sharepoint.com/sites/Team?q=1", "/x", false)]            // query
    [InlineData("not-a-url", "/x", false)]
    [InlineData("https://contoso.sharepoint.com/sites/Team", "/a/../b", false)]           // ".." in the folder
    public void AddressRulesValidate(string site, string folder, bool ok)
    {
        string? problem = AddressRules.Validate("", "sharepoint", new Dictionary<string, string> { ["site"] = site, ["folder"] = folder });
        Assert.Equal(ok, problem is null);
    }

    [Fact(DisplayName = "An empty SharePoint address is not judged (not filled in yet)")]
    public void EmptyAddressNotJudged() =>
        Assert.Null(AddressRules.Validate("", "sharepoint", new Dictionary<string, string> { ["site"] = "", ["folder"] = "" }));

    [Fact(DisplayName = "The SharePoint site and folder normalise to a stable form")]
    public void AddressRulesNormalise()
    {
        Assert.Equal("https://contoso.sharepoint.com/sites/team", AddressRules.Normalise("sharepoint", "site", "https://Contoso.SharePoint.com/sites/Team/"));
        Assert.Equal("sites/Team/Shared Documents/rtm", AddressRules.Normalise("sharepoint", "folder", "/sites/Team/Shared Documents/rtm/"));
    }

    [Fact(DisplayName = "The SharePoint proposal names the host and folder and says no key is stored")]
    public void AddressRulesDescribe()
    {
        StorageProvider p = StorageProviders.Builtin.Single(x => x.Id == "sharepoint");
        StorageProposal proposal = AddressRules.Describe(p, new Dictionary<string, string> { ["site"] = "https://contoso.sharepoint.com/sites/Team", ["folder"] = "/sites/Team/Shared Documents/rtm" });
        Assert.Equal("SharePoint", proposal.Name);
        Assert.Contains("contoso.sharepoint.com", proposal.Detail);
        Assert.Contains("No key is stored", proposal.Detail);
    }

    // ── Open: the cached session feeds the storage; no session asks to sign in ──────────────────────────────────────────────────────────────

    [Fact(DisplayName = "Open builds a SharePoint storage from the cached session, and asks to sign in when there is none")]
    public void OpenUsesTheSession()
    {
        StorageProvider p = StorageProviders.Builtin.Single(x => x.Id == "sharepoint");
        Dictionary<string, string> values = new() { ["site"] = "https://contoso.sharepoint.com/sites/Team", ["folder"] = "/sites/Team/Shared Documents/rtm" };
        Func<string, HttpMessageHandler?>? before = StorageProviders.SharePointSession;
        try
        {
            StorageProviders.SharePointSession = _ => null;   // no session yet
            BoardStorageException asks = Assert.Throws<BoardStorageException>(() => p.Open(values));
            Assert.Contains("Sign in", asks.Message);

            StorageProviders.SharePointSession = _ => SharePointSignIn.BuildHandler([("FedAuth", "v", "contoso.sharepoint.com")], new Uri("https://contoso.sharepoint.com"));
            IBoardStorage storage = p.Open(values);
            Assert.IsType<SharePointStorage>(storage);
            Assert.True(storage.ConditionalWrites);
            (storage as IDisposable)?.Dispose();
        }
        finally { StorageProviders.SharePointSession = before; }
    }
}
