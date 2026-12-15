using System.Collections.Concurrent;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using BoardSync.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// The cross-platform sign-in for the SharePoint board storage (#wi272, Decision 8). The app has no Entra/Azure app registration: the user signs into their own SharePoint in an embedded
/// native web dialog (WebView2 on Windows, WKWebView on Mac, WebKitGTK on Linux, through <see cref="NativeWebDialog"/>), and the session cookies (<c>FedAuth</c>, <c>rtFa</c>, both HttpOnly) are
/// pulled from that dialog's own cookie store and attached to a <see cref="SocketsHttpHandler"/>. That handler is what <see cref="BoardSync.BoardSyncApi.SharePointStorage"/> talks to.
/// <para>
/// Everything that the tests can reach without a window — the cookie → handler assembly and the host-keying — is the pure <see cref="BuildHandler"/>. The Avalonia dialog is a thin shell around it,
/// hosted on a dedicated UI thread of its own so it never touches the Photino main window. Handlers are cached per tenant host, so a second project on the same tenant reuses one sign-in, and a
/// host's cookies are scoped to that exact host so they can never leak into another tenant's handler.
/// </para>
/// <para>
/// A sign-in is kept on this computer (<see cref="SharePointSessionStore"/>), so a restart reuses it the way a browser does: <see cref="TryGetHandler"/> rebuilds the handler from the kept cookies, and the user
/// is asked to sign in only when there is none, or when SharePoint refuses it (the sync then calls <see cref="Forget"/>).
/// </para>
/// </summary>
public sealed class SharePointSignIn
{
    private const string FedAuth = "FedAuth";

    private readonly ConcurrentDictionary<string, HttpMessageHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _avaLock = new();
    private readonly SharePointSessionStore? _store;
    private Task<Dispatcher>? _ui;   // the Avalonia UI thread's dispatcher, started once and kept for the app's life

    /// <summary>Test/opening seam: how the dialog is run, giving the site host's session cookies. The real one opens the native web dialog; a test replaces it so no window and no network are needed.</summary>
    internal Func<Uri, CancellationToken, Task<IReadOnlyList<SessionCookie>>> RunDialog { get; init; }

    /// <summary>Sessions kept in <paramref name="store"/> across restarts; without one (tests) they last for this run only.</summary>
    public SharePointSignIn(SharePointSessionStore? store = null)
    {
        _store = store;
        RunDialog = RunNativeDialogAsync;
    }

    /// <summary>
    /// The session handler for the site's tenant host, or null when there is none. The one in memory, else one rebuilt from the session kept on this computer. Synchronous and window-free: the
    /// storage's <c>Open</c> calls this, never the interactive sign-in.
    /// </summary>
    public HttpMessageHandler? TryGetHandler(string? siteUrl)
    {
        if (Host(siteUrl) is not { } host) return null;
        if (_handlers.TryGetValue(host, out HttpMessageHandler? h)) return h;
        if (_store?.Load(host) is not { } kept) return null;
        return _handlers.GetOrAdd(host, _ => BuildHandler(kept.Select(c => (c.Name, c.Value, c.Domain)), new Uri($"https://{host}/")));
    }

    /// <summary>Forgets the session for the site's host, here and on this computer, so the next sync asks to sign in again and the next sign-in opens the window afresh.</summary>
    public void Forget(string? siteUrl)
    {
        if (Host(siteUrl) is not { } host) return;
        _handlers.TryRemove(host, out _);
        _store?.Forget(host);
    }

    /// <summary>True when there is a session for the site's host, in memory or kept on this computer.</summary>
    public bool HasSession(string? siteUrl) => TryGetHandler(siteUrl) is not null;

    /// <summary>
    /// Returns an authenticated handler for the site's tenant host: the cached one when there is a live session (unless <paramref name="forceInteractive"/>), otherwise it opens the sign-in dialog on the
    /// site's login, waits until the SharePoint session cookies are present, extracts them and builds the handler. One sign-in per host runs at a time; the result is cached under the host.
    /// </summary>
    public async Task<HttpMessageHandler> SignInAsync(string siteUrl, CancellationToken ct = default, bool forceInteractive = false)
    {
        Uri site = ParseSite(siteUrl);
        string host = site.Host.ToLowerInvariant();
        if (!forceInteractive && _handlers.TryGetValue(host, out HttpMessageHandler? cached)) return cached;

        SemaphoreSlim gate = _gates.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!forceInteractive && _handlers.TryGetValue(host, out cached)) return cached;
            IReadOnlyList<SessionCookie> cookies = await RunDialog(site, ct);
            HttpMessageHandler handler = BuildHandler(cookies.Select(c => (c.Name, c.Value, c.Domain)), site);
            _store?.Save(host, cookies.Where(c => DomainMatches(c.Domain, host)));   // kept for the next run: only this host's cookies
            _handlers[host] = handler;
            return handler;
        }
        finally { gate.Release(); }
    }

    // ── the pure part: cookies → handler, host-keyed (unit-tested without Avalonia) ───────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the transport for one site from the cookies a sign-in produced. Only the cookies whose domain belongs to the site's host are kept, each scoped to that exact host, so a handler built for one
    /// tenant can never carry another tenant's session. <c>UseCookies</c> is on so the container's cookies ride every request; redirects are not followed, so an expired sign-in shows as a 3xx the storage reports.
    /// </summary>
    internal static SocketsHttpHandler BuildHandler(IEnumerable<(string Name, string Value, string Domain)> cookies, Uri site)
    {
        string host = site.Host;
        Uri scope = new($"https://{host}/");
        CookieContainer jar = new();
        foreach ((string name, string value, string domain) in cookies)
        {
            if (string.IsNullOrEmpty(name) || value is null || !DomainMatches(domain, host)) continue;
            jar.Add(scope, new Cookie(name, value) { Domain = host, Path = "/", Secure = true, HttpOnly = true });
        }
        return new SocketsHttpHandler
        {
            CookieContainer = jar,
            UseCookies = true,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
    }

    /// <summary>True when a cookie's domain covers the host: the same host, or a parent domain (a leading-dot or bare parent such as <c>.sharepoint.com</c> for <c>contoso.sharepoint.com</c>).</summary>
    internal static bool DomainMatches(string? cookieDomain, string host)
    {
        if (string.IsNullOrEmpty(cookieDomain)) return true;   // a host-only cookie read without a domain belongs to the host it was read from
        string d = cookieDomain.TrimStart('.');
        return host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Host(string? siteUrl) =>
        Uri.TryCreate(siteUrl?.Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri) && uri.Host.Length > 0 ? uri.Host.ToLowerInvariant() : null;

    private static Uri ParseSite(string siteUrl)
    {
        if (!Uri.TryCreate(siteUrl?.Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new BoardStorageException("The site address is not a web address. Use the SharePoint site's address, for example https://<tenant>.sharepoint.com/sites/<site>.");
        return uri;
    }

    // ── the shell: the native web dialog on its own UI thread (never touched by the tests) ────────────────────────────────────────────────────

    /// <summary>A bare Avalonia application: it hosts only the sign-in dialog, on its own thread, and draws nothing of its own.</summary>
    private sealed class SignInApp : Application { }

    /// <summary>
    /// Avalonia needs a platform and a dispatcher of its own. The main app is Photino, so this spins a single dedicated UI thread (STA on Windows, for WebView2), sets Avalonia up on it without starting a
    /// lifetime, and runs its dispatcher loop. The thread is kept for the app's life; every dialog is marshalled onto it. It never interferes with the Photino window, which has its own thread and loop.
    /// </summary>
    private Task<Dispatcher> AvaloniaUi()
    {
        lock (_avaLock)
        {
            if (_ui is not null) return _ui;
            TaskCompletionSource<Dispatcher> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Thread thread = new(() =>
            {
                try
                {
                    AppBuilder.Configure<SignInApp>().UsePlatformDetect().SetupWithoutStarting();
                    ready.SetResult(Dispatcher.UIThread);
                    Dispatcher.UIThread.MainLoop(CancellationToken.None);   // runs for the app's life; the process ending stops it
                }
                catch (Exception e) { ready.TrySetException(e); }
            })
            { IsBackground = true, Name = "SharePoint sign-in" };
            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return _ui = ready.Task;
        }
    }

    private async Task<IReadOnlyList<SessionCookie>> RunNativeDialogAsync(Uri site, CancellationToken ct)
    {
        Dispatcher ui = await AvaloniaUi();
        TaskCompletionSource<IReadOnlyList<SessionCookie>> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await ui.InvokeAsync(() =>
        {
            NativeWebDialog dialog = new()
            {
                Title = $"Sign in to SharePoint — {site.Host}",
                CanUserResize = true,
                Source = site,
            };
            DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(750) };
            bool finished = false;

            async void TryFinish()
            {
                if (finished) return;
                if (dialog.TryGetCookieManager() is not { } manager) return;
                IReadOnlyList<Cookie> all;
                try { all = await manager.GetCookiesAsync(); }
                catch { return; }   // the engine is not ready yet; the poll tries again
                List<Cookie> mine = [.. all.Where(c => DomainMatches(c.Domain, site.Host))];
                if (!mine.Any(c => string.Equals(c.Name, FedAuth, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Value))) return;
                finished = true;
                poll.Stop();
                done.TrySetResult([.. mine.Select(c => new SessionCookie(c.Name, c.Value, c.Domain, c.Expires == DateTime.MinValue ? null : c.Expires.ToUniversalTime()))]);
                dialog.Close();
            }

            poll.Tick += (_, _) => TryFinish();
            dialog.NavigationCompleted += (_, _) => TryFinish();
            dialog.Closing += (_, _) =>
            {
                poll.Stop();
                if (!finished) done.TrySetException(new BoardStorageException($"The sign-in window for {site.Host} was closed before the sign-in finished. Open it again and complete the sign-in."));
            };
            if (ct.CanBeCanceled)
                ct.Register(() => ui.Post(() => { if (!finished) { poll.Stop(); done.TrySetCanceled(ct); dialog.Close(); } }, DispatcherPriority.Normal));

            poll.Start();
            dialog.Navigate(site);
            dialog.Show();
        });
        return await done.Task;
    }
}
