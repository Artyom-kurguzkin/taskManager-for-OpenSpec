# SharePoint board storage via the WebView2 session, 14 Dec 2026

- **Status:** plan, 2026-12-14. Stage 0 (spike) and Stage 1 (provider + 44 tests, suite 536/536 green) are done and merged into the working tree, uncommitted. Remaining: Stage 2 (cross-platform Avalonia sign-in window) and Stage 3 (settings/provider descriptor). Work item #wi272.
- **Author:** Claude (agent)
- **Depends on:** the owner providing a real SharePoint site to spike against, and that site's tenant not blocking an embedded WebView2 session with Conditional Access.

## Why

Owner wants a SharePoint option for board sync (#wi272 1.2, "support for blob storage" widened to SharePoint in chat, 14 Dec). The owner cannot register an Entra app (Azure sign-up needs a card; a personal Microsoft account can't register one), so the supported Graph + MSAL route is out unless a customer's admin owns the registration.

Owner's decision, 14 Dec: take the route that needs no registration — reuse the user's own authenticated SharePoint session from the app's embedded WebView2. It is the user's own account and data, with the user's own delegated permissions. Microsoft does not support this for apps, so it is best-effort sync, not a guarantee.

## The route

Sign into the SharePoint site in an embedded webview (MFA, Conditional Access and all, on Microsoft's own page); the session cookies (`FedAuth`, `rtFa`) live in that webview's cookie store. The provider reuses them. Because the app must run on Mac as well as Windows, the sign-in webview is **Avalonia.Controls.WebView** (cross-platform; see Decision 8), not the app's own Photino shell (which exposes no cookie API):

- **Extract and attach:** `NativeWebView.TryGetCookieManager().GetCookiesAsync()` → a `SocketsHttpHandler.CookieContainer` → call the SharePoint REST API from `HttpClient` like any other provider.
- POST writes also need `X-RequestDigest` from `_api/contextinfo`, re-fetched about every 30 minutes.

The provider is one new `IBoardStorage` beside `S3Storage`; the sync loop is untouched (its version tokens are already opaque — SharePoint ETags fit where S3 ETags are today).

## Spike findings (14 Dec, browser console, real site)

Proven with REST calls from the signed-in page against the owner's own SharePoint test site and library:

- The session reaches `_api` (`GET _api/web` → 200). Conditional Access does not block API use for this tenant.
- **Create-if-absent is enforced:** `Files/add(overwrite=false)` → 200, then 400 on the existing name.
- **File *content* has no compare-and-swap:** `PUT …/$value` with a stale `If-Match` returned 204 and advanced the file (`,1`→`,2`→`,3`); `If-None-Match` on `$value` is ignored (304 never returned). So the manifest cannot be a file.
- **List items enforce compare-and-swap:** a MERGE PATCH with the current `If-Match` → 204; with a stale `If-Match` → **412**, and the item etag stayed put. List-item etags are simple counters (`"1"`, `"2"`).

Resolved 14 Dec (S0b, app harness): the cookies work from `HttpClient` too. `CookieManager.GetCookiesAsync` returns the HttpOnly `FedAuth` (1464 chars) and `rtFa` (632 chars); attached to a plain `HttpClient` the full sequence runs against the real site — reachability 200, and the stale `If-Match` MERGE → 412 (SharePoint names the mismatch). So the provider is a clean `HttpClient` class; the in-page `ExecuteScriptAsync` route is not needed.

## Contract mapping (SharePoint REST, cookie auth)

| `IBoardStorage` call | SharePoint REST |
|---|---|
| `Get` | `GetFileByServerRelativeUrl('…')/$value`; ETag from the file metadata |
| `GetIfChanged` | the same GET with `If-None-Match: <etag>` → 304 |
| `Put` OnlyIfAbsent | `Files/add(url='…',overwrite=false)` → fails if present |
| `Put` OnlyIfVersion | PUT to `…/$value` with `If-Match: <etag>` → 412 if moved |
| `Delete` | `X-HTTP-Method: DELETE` with `If-Match` |
| `List` | `Folder('…')/Files` → names + ETags |

**Resolved (see Spike findings).** Objects are written once with create-if-absent and never overwritten, so they need no CAS — files are right for them. The manifest, the only thing that needs compare-and-swap, cannot be a file (file content ignores `If-Match`); it lives instead in **one list item's field**, swapped by a MERGE PATCH with `If-Match` (proven 412 on a stale tag) — content and version move atomically in one call.

Provider shape: objects → files (`add(overwrite=false)`, `$value` GET, ETag as version, `Files` enumeration for `List`); manifest → a dedicated one-item list (`Get`/`GetIfChanged` read the item's field and its etag; `Put` with `OnlyIfVersion` is the conditional MERGE PATCH, 412 → "someone wrote first"). Only the manifest uses `OnlyIfVersion`/`GetIfChanged`, so the special-case matches real usage and the sync loop stays untouched.

Caveats: a multiline text column caps near 64k chars — enough for a few hundred board files; a bigger board shards the manifest across items or compresses it (future work). The manifest list is created on first connect (needs manage-lists rights). Writes need `X-RequestDigest` (refetched ~30 min) and must honour `429 Retry-After`.

## Matching sessions to sync targets

Several projects may point at different tenants/companies. The match key is the **tenant host**, and cookies are already partitioned by host, so the match is free: derive the host from the project's configured URL and ask the jar for that host's cookies.

The trap is the shared `login.microsoftonline.com` session: in one cookie jar, signing into one tenant SSOs that account into the next, colliding when two projects need different accounts. **Fix: one WebView2 profile per tenant host** (`CoreWebView2ControllerOptions.ProfileName`, runtime ≥ Edge 102), which isolates cookies and the login session. Key the profile by host, e.g. `spo-contoso-sharepoint-com`.

State lives in three places:
- **Project config (in the repo):** the target — site URL + folder path (the *where*). No secret.
- **WebView2 profile, keyed by host:** the session (the *who*), persisted by WebView2 in its user-data folder, encrypted at rest with DPAPI — survives restarts, no re-sign-in each launch. The app stores no tokens itself.
- **Sign-in trigger:** a sync for host H that gets 401/403 or finds no `FedAuth` opens the WebView2 window on H's profile at that site; the user signs in; retry.

Handles cleanly: guest access (still resolves to the host's own `FedAuth`), and several projects on one tenant (shared profile, one sign-in).

## Risks

- **Conditional manifest write** — unverified; the spike must prove it (see Stage 0). Fallback: per-device manifests.
- **Session lifetime** — the cookies expire in hours to a couple of days, sliding; the app re-pops sign-in. Conditional Access can shorten or block non-interactive reuse. Not in the owner's control.
- **Unsupported** — Microsoft can change sign-in or cookie behaviour and break it with no notice.
- **Throttling** — 429 with `Retry-After` on the first bulk upload; the provider honours it.
- **No web edition** — a plain browser build has no WebView2 to borrow a session from. Desktop only.

## Decisions (owner's unless marked default)

1. Reuse the WebView2 session; no app registration.
2. Desktop only for now.
3. Default: the SharePoint connection string is the site URL + folder, no secret.
4. Default: server-relative folder under a document library.
5. Default: one WebView2 profile per tenant host; the app maps host → profile, cookies stay in WebView2's own store.
6. The manifest lives in a list item (compare-and-swap via `If-Match`); objects are write-once files. Proven on the owner's site, 14 Dec.
7. SharePoint is a **generic, user-configured provider** — any tenant, site and library, entered in settings like the S3 provider (site URL + library/folder as its fields); nothing is hardcoded (the spike harness's fixed site is throwaway). The tool is open-licence and shared, so each user signs into their own SharePoint via the sign-in window — there is no shared app registration for anyone to own.
8. **Sign-in window = Avalonia.Controls.WebView, not WinForms/WebView2-SDK** (owner, 14 Dec). The app must run on Mac, so a Windows-only webview is out. Photino (the app's own shell) exposes neither a cookie API nor reliable `ExecuteScript`-with-result, so the login webview has to be a *separate* control. [`Avalonia.Controls.WebView`](https://docs.avaloniaui.net/controls/web/nativewebview) (MIT) wraps the same native engines Photino uses (WebView2 / WKWebView / WebKitGTK) and exposes `NativeWebView.TryGetCookieManager().GetCookiesAsync()` on all three OSes. Rejected: DotNetBrowser (commercial — conflicts with open licence), CefGlue (~150 MB Chromium bundle, breaks single-exe), in-page-fetch transport (Photino can't `ExecuteScript`-with-result; binary objects choke on the base64 string bridge). Cost accepted: Avalonia is pulled in as a dependency and hosts *only* the login window; the main app stays Photino. The `HttpClient`-based `SharePointStorage` is unchanged — it already takes an `HttpMessageHandler`, so the extracted `FedAuth`/`rtFa` go into a `CookieContainer` on a `SocketsHttpHandler` and plug straight in.

## Tasks

Each is sized for one subagent and ends in checks another agent can run. A builder (the cheapest capable model, named per task) does the task; an Opus reviewer runs the checks and the whole suite and merges. Nobody commits.

### Stage 0 — session spike (go/no-go for everything after)

- [x] S0a — API spike (browser console, 14 Dec): reachability, create-if-absent, file-content CAS (none), list-item CAS (412). Done; see Spike findings. Architecture settled: manifest = list item, objects = files.
- [x] S0b — app harness (14 Dec): confirmed. HttpOnly `FedAuth`/`rtFa` pulled from WebView2's `CookieManager` attach to a plain `HttpClient`; the full sequence works against the real site (reachability 200, stale `If-Match` MERGE → 412). Extract-and-attach works → the provider is a clean `HttpClient` class, no in-page `ExecuteScriptAsync`. Harness kept at DevResources/spikes/sharepoint-session/ (throwaway).

### Stage 1 — provider (only if Stage 0 passes)

- [x] S1 (14 Dec): `SharePointStorage : IBoardStorage` built and merged — the six calls, `X-RequestDigest` caching, `Retry-After` on 429 (5 retries), `StorageLimits` caps, path checks, auth-failure messages. Takes `HttpMessageHandler? handler = null` as the cookie/transport seam; manifest in an `rtm-manifest` list (MERGE + `If-Match`, 412 → `Written:false`), list/column provisioned on first write; objects as files (`add(overwrite=false)`, 404 → create folders + retry). `BoardSyncApi.SharePointStorage(siteUrl, folder, manifestList?, handler?)` factory + `TestConnection`. 44 tests against a fake handler, whole suite 536/536 green.

### Stage 2 — cross-platform sign-in window (Avalonia)

- [ ] S2: an Avalonia sign-in window (Decision 8). A `SharePointSignIn` service that, for a target site URL, opens an `Avalonia.Controls.WebView` window on that tenant's login page, waits for sign-in to land on the SharePoint origin, pulls `FedAuth`/`rtFa` via `NativeWebView.TryGetCookieManager().GetCookiesAsync()`, and returns a `SocketsHttpHandler` whose `CookieContainer` holds them (ready for the S1 factory's `handler`). Host-keyed so two tenants don't share a session (one Avalonia webview profile/user-data dir per host; cookies partitioned by host anyway). Sign-in trigger: a sync that 401/403s or finds no `FedAuth` for host H opens the window on H, user signs in, retry. **Integration risks for the builder to resolve:** (a) `Avalonia.Controls.WebView` package targets a framework compatible with .NET 10; (b) a single Avalonia window can be hosted from inside the Photino process without converting the app (spin up a minimal Avalonia `AppBuilder` for the login window only); (c) WebView2 runtime is shared cleanly between Photino and Avalonia on Windows. A unit test proves the host→cookie match (right host's cookies returned, two hosts don't bleed) with the native webview faked; the live sign-in against real SharePoint is the owner's hands-on check.

### Stage 3 — settings and connection string

- [ ] S3: a SharePoint provider in `StorageProviders` (site URL + folder, no secret field); the `rtm-storage:` connection string carries provider + site + folder; "Test connection" drives the probe through the session. Settings UI and its tests, matching the S3 provider's.
