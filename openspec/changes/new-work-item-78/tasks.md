# Tasks

## 1. Tasks

- [x] 1.1 Sharing bucket storage (or any other) should be easier. it should be a single connection string #n1050
- [x] 1.2 Support for blob storage #n1051
- [x] 1.3 Spike (console, 14 Dec): architecture settled — manifest = a list item (If-Match CAS, 412 proven), objects = write-once files; file content has no CAS <!-- agent: Claude dec14 -->
- [x] 1.4 App harness (done 14 Dec): cookies from WebView2 CookieManager (HttpOnly FedAuth+rtFa) attach to a plain HttpClient; full sequence works on the real site (reachability 200, stale If-Match MERGE 412). Provider = clean HttpClient class, no in-page fetch needed <!-- agent: Claude dec14 -->
- [x] 1.5 SharePointStorage : IBoardStorage — objects as files, manifest as a list-item MERGE PATCH with If-Match, X-RequestDigest, 429 Retry-After <!-- agent: Claude dec14 -->
- [x] 1.6 Cross-platform sign-in window (Avalonia.Controls.WebView NativeWebDialog) — extract FedAuth/rtFa via TryGetCookieManager().GetCookiesAsync() into a SocketsHttpHandler; host-keyed so tenants don't bleed; sign-in trigger on 401/403 or missing FedAuth <!-- agent: Claude dec14 -->
- [x] 1.7 Settings: SharePoint provider (site URL + folder, no secret); Test connection. The one-line connection string is #wi279 <!-- agent: Claude dec14 -->
- [x] 1.8 Popup prompt to sign in: when a project uses SharePoint with no session, a sync pass raises a warning toast “Sign in to SharePoint (host)…” with a “Sign in” button that opens the window and re-syncs (once per host; re-arms after) <!-- agent: Claude dec14 -->
- [x] 1.9 the notification to sign in to sharepoint should hang untill i close it #n1151
- [x] 1.10 Keep the SharePoint session across restarts (sealed cookie store); show the Sign in toast only when SharePoint refuses the session or there is none; Sign out in Settings <!-- agent: Claude wi272 -->
