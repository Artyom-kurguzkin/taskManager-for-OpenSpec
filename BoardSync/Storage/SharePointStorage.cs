using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using BoardSync.PublicDTOs;

namespace BoardSync.Storage;

/// <summary>
/// A SharePoint document-library folder over plain HttpClient and the SharePoint REST API (#wi272). The session is whatever the handler carries (production hands it the signed-in
/// cookies of the app's own browser session; tests hand it a fake): this class knows nothing about how the user signed in.
/// Objects (every path except "manifest.json") are write-once files under the folder; their version is the file's ETag, read from the file's metadata (the content download carries none).
/// File content has no compare-and-swap in SharePoint, so the manifest, the only thing that needs one, lives in a single item of a small list of its own, in a multiline text column:
/// a MERGE with If-Match swaps content and version in one call (412 = someone else wrote first).
/// Writes carry the request digest (X-RequestDigest), fetched from _api/contextinfo, kept about 25 minutes and fetched again once when SharePoint says it is no longer good.
/// </summary>
internal sealed class SharePointStorage : IBoardStorage, IDisposable
{
    internal const string ManifestPath = "manifest.json";
    internal const string DefaultManifestList = "rtm-manifest";
    internal const string ManifestColumn = "RtmManifest";
    /// <summary>A multiline text column holds about 64,000 characters; a manifest beyond this is refused clearly (sharding it over several items is future work).</summary>
    internal const int ManifestMaxChars = 63_000;

    private const string Verbose = "application/json;odata=verbose";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DigestLifetime = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromMinutes(2);
    private const int MaxThrottleRetries = 5;
    private const int MaxFolders = 5000;

    /// <summary>Redirects are never followed (an expired sign-in redirects to a login page) and no cookies of its own are kept; the production handler is the caller's, with the session's cookies.</summary>
    private static readonly SocketsHttpHandler SharedHandler = new() { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };

    private readonly string _site;          // https://example.sharepoint.com/sites/Team, no trailing slash
    private readonly string _folder;        // /sites/Team/Shared Documents/rtm, no trailing slash
    private readonly string _list;          // the manifest list's title
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _digestLock = new(1, 1);
    private string? _digest;
    private DateTimeOffset _digestExpires;
    private readonly ConcurrentDictionary<string, bool> _folders = new(StringComparer.Ordinal);
    private bool _provisioned;
    private int? _itemId;
    private string? _itemType;

    /// <summary>Test seams: how a throttled request waits, and what time the digest's life is measured against.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (span, ct) => Task.Delay(span, ct);
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public SharePointStorage(string siteUrl, string folder, string? manifestList, HttpMessageHandler? handler)
    {
        if (!Uri.TryCreate(siteUrl?.Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new BoardStorageException("The site address is not a web address. Use the SharePoint site's address, for example https://<tenant>.sharepoint.com/sites/<site>.");
        if (uri.UserInfo.Length > 0) throw new BoardStorageException("The site address must not contain a user name or password. You sign in to the site in the browser window instead.");
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0) throw new BoardStorageException("The site address must be an address only, without a query (?) or a fragment (#).");
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            throw new BoardStorageException("The site address uses plain http, which sends the board in clear text. Use an https address (http is only accepted for localhost).");
        _site = uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');

        string rel = "/" + (folder ?? "").Trim().Trim('/');
        if (rel == "/") throw new BoardStorageException("The folder is empty. Use the folder's server-relative path, for example /sites/<site>/Shared Documents/rtm.");
        foreach (string part in rel[1..].Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.Contains('\\'))
                throw new BoardStorageException("The folder has an empty, \".\" or \"..\" part or a backslash. Use plain names separated by single slashes.");
        string sitePath = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
        if (sitePath.Length > 0 && !rel.StartsWith(sitePath + "/", StringComparison.OrdinalIgnoreCase))
            throw new BoardStorageException($"The folder \"{rel}\" is not inside the site {sitePath}. Start the folder's path with the site's, for example {sitePath}/Shared Documents/rtm.");
        _folder = rel;

        _list = string.IsNullOrWhiteSpace(manifestList) ? DefaultManifestList : manifestList.Trim();
        _http = new HttpClient(handler ?? SharedHandler, disposeHandler: false) { Timeout = RequestTimeout };
    }

    /// <summary>Releases this storage's HttpClient. The handler (and the session in it) stays the caller's.</summary>
    public void Dispose() => _http.Dispose();

    public bool ConditionalWrites => true;

    // ---- the contract ----------------------------------------------------------------------------------------------------------------------

    public async Task<StoredFile?> Get(string path, CancellationToken ct = default)
    {
        StoragePath.Check(path);
        return path == ManifestPath ? await ReadManifest(ct) : await ReadObject(path, null, ct);
    }

    public async Task<bool> GetTo(string path, Stream destination, CancellationToken ct = default)
    {
        StoragePath.Check(path);
        if (path == ManifestPath)
        {
            StoredFile? manifest = await ReadManifest(ct);
            if (manifest is null) return false;
            await destination.WriteAsync(manifest.Bytes, ct);
            return true;
        }
        if (await FileEtag(path, ct) is null) return false;
        Reply r = await Send(new(HttpMethod.Get, Api(FileRoot(path) + "/$value"), Accept: "*/*"), "read", path, StorageLimits.For(path), ct, destination);
        if (r.Status == HttpStatusCode.NotFound) return false;
        if (!r.Ok) throw Unexpected(r, "read", path);
        return true;
    }

    public async Task<StoredFile?> GetIfChanged(string path, string? version, CancellationToken ct = default)
    {
        StoragePath.Check(path);
        if (path == ManifestPath)
        {
            Item? item = await ReadItem(withText: false, ct);
            if (item is null) return null;
            if (version is not null && version == item.Etag) return StoredFile.NotModified;
            return await ReadManifest(ct);
        }
        return await ReadObject(path, version, ct);
    }

    public async Task<PutResult> Put(string path, byte[] bytes, PutCondition condition, CancellationToken ct = default)
    {
        StoragePath.Check(path);
        ArgumentNullException.ThrowIfNull(bytes);
        return path == ManifestPath ? await PutManifest(bytes, condition, ct) : await PutObject(path, bytes, condition, ct);
    }

    public async Task Delete(string path, CancellationToken ct = default)
    {
        StoragePath.Check(path);
        if (path == ManifestPath)
        {
            Item? item = await ReadItem(withText: false, ct);
            if (item is null) return;
            Reply d = await Send(new(HttpMethod.Post, Api(ItemRoot(item.Id)), Write: true, Headers: Override("DELETE", "*")), "delete", path, StorageLimits.Listing, ct);
            _itemId = null;
            if (!d.Ok && d.Status != HttpStatusCode.NotFound) throw Unexpected(d, "delete", path);
            return;
        }
        Reply r = await Send(new(HttpMethod.Post, Api(FileRoot(path)), Write: true, Headers: Override("DELETE", "*")), "delete", path, StorageLimits.Listing, ct);
        if (!r.Ok && r.Status != HttpStatusCode.NotFound) throw Unexpected(r, "delete", path);
    }

    public async Task<IReadOnlyList<StoredEntry>> List(string prefix, CancellationToken ct = default)
    {
        StoragePath.CheckPrefix(prefix);
        int slash = prefix.LastIndexOf('/');
        List<StoredEntry> entries = [];
        await Walk(slash < 0 ? "" : prefix[..slash], prefix, entries, [MaxFolders], ct);
        if (ManifestPath.StartsWith(prefix, StringComparison.Ordinal) && await ReadItem(withText: false, ct) is { } manifest)
            entries.Add(new StoredEntry(ManifestPath, manifest.Etag));
        return entries;
    }

    // ---- objects: files --------------------------------------------------------------------------------------------------------------------

    private async Task<StoredFile?> ReadObject(string path, string? knownVersion, CancellationToken ct)
    {
        // The version is read first: if the file moves on in between, the bytes are newer than their version, which only makes the next pass read again.
        string? etag = await FileEtag(path, ct);
        if (etag is null) return null;
        if (knownVersion is not null && knownVersion == etag) return StoredFile.NotModified;
        Reply r = await Send(new(HttpMethod.Get, Api(FileRoot(path) + "/$value"), Accept: "*/*"), "read", path, StorageLimits.For(path), ct);
        if (r.Status == HttpStatusCode.NotFound) return null;
        if (!r.Ok) throw Unexpected(r, "read", path);
        return new StoredFile(r.Body, etag);
    }

    /// <summary>The file's ETag from its entity metadata (the $value download has none); null when the file is not there.</summary>
    private async Task<string?> FileEtag(string path, CancellationToken ct)
    {
        Reply r = await Send(new(HttpMethod.Get, Api(FileRoot(path) + "?$select=ETag")), "read", path, StorageLimits.Listing, ct);
        if (r.Status == HttpStatusCode.NotFound) return null;
        if (!r.Ok) throw Unexpected(r, "read", path);
        using JsonDocument doc = Parse(r, "read", path);
        return EtagOf(doc.RootElement) ?? throw new BoardStorageException($"SharePoint did not say which version \"{path}\" has, so it cannot be synced. Check that {_site} is a SharePoint site and the sign-in is still good.");
    }

    private async Task<PutResult> PutObject(string path, byte[] bytes, PutCondition condition, CancellationToken ct)
    {
        // SharePoint cannot swap file content only-if-unchanged. Objects are write-once, so nothing needs it; for a caller that asks anyway the version is checked first (not atomic).
        if (condition.Kind == PutKind.OnlyIfVersion && await FileEtag(path, ct) != condition.Version) return new PutResult(false, null);

        bool overwrite = condition.Kind != PutKind.OnlyIfAbsent;
        Reply r = await AddFile(path, bytes, overwrite, ct);
        if (r.Status == HttpStatusCode.NotFound)
        {
            _folders.Clear();       // the folder may have been removed since it was last made
            await EnsureFolders(path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "", ct);
            r = await AddFile(path, bytes, overwrite, ct);
        }
        if (r.Ok)
        {
            using JsonDocument doc = Parse(r, "write", path);
            string? etag = EtagOf(doc.RootElement) ?? await FileEtag(path, ct);
            return new PutResult(true, etag ?? throw new BoardStorageException($"SharePoint saved \"{path}\" but did not say which version it has."));
        }
        // "Already there" is a 400 or a 409; a 400 is also what a refused name looks like, so the file itself decides.
        if (condition.Kind == PutKind.OnlyIfAbsent && (r.Status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict) && await FileEtag(path, ct) is not null)
            return new PutResult(false, null);
        throw Unexpected(r, "write", path);
    }

    private Task<Reply> AddFile(string path, byte[] bytes, bool overwrite, CancellationToken ct)
    {
        int slash = path.LastIndexOf('/');
        string dir = slash < 0 ? _folder : _folder + "/" + path[..slash];
        string name = path[(slash + 1)..];
        string url = Api(FolderRoot(dir) + $"/Files/add(url='{Esc(name)}',overwrite={(overwrite ? "true" : "false")})");
        return Send(new(HttpMethod.Post, url, bytes, "application/octet-stream", Write: true), "write", path, StorageLimits.Listing, ct);
    }

    /// <summary>Makes the base folder and every folder down to <paramref name="relativeDir"/>. Adding a folder that is there answers 200, so no existence check is needed.</summary>
    private async Task EnsureFolders(string relativeDir, CancellationToken ct)
    {
        string current = _folder;
        List<string> chain = [current];
        if (relativeDir.Length > 0)
            foreach (string part in relativeDir.Split('/')) chain.Add(current += "/" + part);
        foreach (string folder in chain)
        {
            if (_folders.ContainsKey(folder)) continue;
            Reply r = await Send(new(HttpMethod.Post, Api($"web/Folders/add('{LitPath(folder)}')"), Write: true), "create the folder", folder, StorageLimits.Listing, ct);
            if (r.Status == HttpStatusCode.NotFound)
                throw new BoardStorageException($"The folder \"{folder}\" could not be created because the place it belongs in does not exist. Check the folder path: its document library must be there.");
            if (!r.Ok) throw Unexpected(r, "create the folder", folder);
            _folders[folder] = true;
        }
    }

    private async Task Walk(string dir, string prefix, List<StoredEntry> into, int[] budget, CancellationToken ct)
    {
        string folder = dir.Length == 0 ? _folder : _folder + "/" + dir;
        Reply files = await Send(new(HttpMethod.Get, Api(FolderRoot(folder) + "/Files?$select=Name,ETag")), "list", prefix, StorageLimits.Listing, ct);
        if (files.Status == HttpStatusCode.NotFound) return;
        if (!files.Ok) throw Unexpected(files, "list", prefix);
        using (JsonDocument doc = Parse(files, "list", prefix))
            foreach (JsonElement f in Results(doc))
            {
                string rel = (dir.Length == 0 ? "" : dir + "/") + (Str(f, "Name") ?? "");
                if (rel.StartsWith(prefix, StringComparison.Ordinal)) into.Add(new StoredEntry(rel, EtagOf(f) ?? ""));
            }

        Reply folders = await Send(new(HttpMethod.Get, Api(FolderRoot(folder) + "/Folders?$select=Name")), "list", prefix, StorageLimits.Listing, ct);
        if (!folders.Ok) throw Unexpected(folders, "list", prefix);
        List<string> subs = [];
        using (JsonDocument doc = Parse(folders, "list", prefix))
            foreach (JsonElement f in Results(doc))
            {
                string rel = (dir.Length == 0 ? "" : dir + "/") + (Str(f, "Name") ?? "");
                if ((rel + "/").StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(rel + "/", StringComparison.Ordinal)) subs.Add(rel);
            }
        foreach (string sub in subs)
        {
            if (--budget[0] < 0) throw new BoardStorageException($"The folder has more than {MaxFolders} sub-folders under \"{prefix}\", so the listing was given up on.");
            await Walk(sub, prefix, into, budget, ct);
        }
    }

    // ---- the manifest: one list item --------------------------------------------------------------------------------------------------------

    private sealed record Item(int Id, string Etag, string Type, string Text);

    private async Task<StoredFile?> ReadManifest(CancellationToken ct)
    {
        Item? item = await ReadItem(withText: true, ct);
        if (item is null) return null;
        byte[] bytes = Encoding.UTF8.GetBytes(item.Text);
        if (bytes.Length > StorageLimits.ManifestMax) throw StorageLimits.TooBig(ManifestPath, StorageLimits.ManifestMax);
        return new StoredFile(bytes, item.Etag);
    }

    /// <summary>The first item of the manifest list (lowest id), or null when the list or the item is not there.</summary>
    private async Task<Item?> ReadItem(bool withText, CancellationToken ct)
    {
        string select = withText ? $"Id,{ManifestColumn}" : "Id";
        Reply r = await Send(new(HttpMethod.Get, Api(ListRoot + $"/items?$select={select}&$orderby=Id&$top=1")), "read", ManifestPath, StorageLimits.ManifestMax * 2, ct);
        if (r.Status == HttpStatusCode.NotFound) return null;
        if (!r.Ok) throw Unexpected(r, "read", ManifestPath);
        using JsonDocument doc = Parse(r, "read", ManifestPath);
        foreach (JsonElement e in Results(doc)) return Remember(ItemOf(e, ManifestPath));
        return null;
    }

    private Item ItemOf(JsonElement e, string subject)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("d", out JsonElement d)) e = d;
        if (!e.TryGetProperty("Id", out JsonElement id) || id.ValueKind != JsonValueKind.Number || EtagOf(e) is not { } etag)
            throw new BoardStorageException($"SharePoint answered with an item that has no id or version when trying to read \"{subject}\". Check that the list \"{_list}\" is the one Repo Tasks made.");
        string type = e.TryGetProperty("__metadata", out JsonElement m) && m.TryGetProperty("type", out JsonElement t) && t.GetString() is { } ts ? ts : _itemType ?? "";
        return new Item(id.GetInt32(), etag, type, Str(e, ManifestColumn) ?? "");
    }

    private Item Remember(Item item)
    {
        _itemId = item.Id;
        if (item.Type.Length > 0) _itemType = item.Type;
        return item;
    }

    private async Task<PutResult> PutManifest(byte[] bytes, PutCondition condition, CancellationToken ct)
    {
        if (bytes.Length > StorageLimits.ManifestMax) throw StorageLimits.TooBig(ManifestPath, StorageLimits.ManifestMax);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (ArgumentException e) { throw new BoardStorageException("The manifest is not text, so it cannot be kept in a SharePoint list.", e); }
        if (text.Length > ManifestMaxChars)
            throw new BoardStorageException($"The board's manifest is {text.Length:N0} characters, more than the {ManifestMaxChars:N0} a SharePoint list column holds. This board has outgrown SharePoint as its storage; use another storage for it.");

        if (condition.Kind == PutKind.OnlyIfVersion)
        {
            int? id = _itemId ?? (await ReadItem(withText: false, ct))?.Id;
            return id is null ? new PutResult(false, null) : await Merge(id.Value, condition.Version!, text, ct);
        }

        await Provision(ct);
        Item? existing = await ReadItem(withText: false, ct);
        if (existing is not null) return condition.Kind == PutKind.OnlyIfAbsent ? new PutResult(false, null) : await Merge(existing.Id, "*", text, ct);

        Item created = Remember(await CreateItem(text, ct));
        Item? first = await ReadItem(withText: false, ct);
        if (first is null || first.Id == created.Id) return new PutResult(true, created.Etag);
        // Two computers created the item at once: the lowest id is the manifest, the other one is removed.
        await Send(new(HttpMethod.Post, Api(ItemRoot(created.Id)), Write: true, Headers: Override("DELETE", "*")), "delete", ManifestPath, StorageLimits.Listing, ct);
        return condition.Kind == PutKind.OnlyIfAbsent ? new PutResult(false, null) : await Merge(first.Id, "*", text, ct);
    }

    /// <summary>MERGE the item with If-Match: 204 swaps content and version in one call, 412 means someone else wrote first.</summary>
    private async Task<PutResult> Merge(int id, string ifMatch, string text, CancellationToken ct)
    {
        string type = _itemType ?? await ItemType(ct);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["__metadata"] = new Dictionary<string, string> { ["type"] = type }, [ManifestColumn] = text });
        Reply r = await Send(new(HttpMethod.Post, Api(ItemRoot(id)), body, Verbose, Write: true, Headers: Override("MERGE", ifMatch)), "write", ManifestPath, StorageLimits.Listing, ct);
        if (r.Status is HttpStatusCode.PreconditionFailed) return new PutResult(false, null);
        if (r.Status == HttpStatusCode.NotFound) { _itemId = null; return new PutResult(false, null); }
        if (!r.Ok) throw Unexpected(r, "write", ManifestPath);
        string? etag = r.ETag ?? (await ReadItem(withText: false, ct))?.Etag;
        return new PutResult(true, etag ?? throw new BoardStorageException("SharePoint saved the manifest but did not say which version it has."));
    }

    private async Task<Item> CreateItem(string text, CancellationToken ct)
    {
        string type = _itemType ?? await ItemType(ct);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["__metadata"] = new Dictionary<string, string> { ["type"] = type }, ["Title"] = "manifest", [ManifestColumn] = text });
        Reply r = await Send(new(HttpMethod.Post, Api(ListRoot + "/items"), body, Verbose, Write: true), "write", ManifestPath, StorageLimits.Listing, ct);
        if (!r.Ok) throw Unexpected(r, "write", ManifestPath);
        using JsonDocument doc = Parse(r, "write", ManifestPath);
        return ItemOf(doc.RootElement, ManifestPath) with { Text = text };
    }

    private async Task<string> ItemType(CancellationToken ct)
    {
        Reply r = await Send(new(HttpMethod.Get, Api(ListRoot + "?$select=ListItemEntityTypeFullName")), "read", _list, StorageLimits.Listing, ct);
        if (!r.Ok) throw Unexpected(r, "read", _list);
        using JsonDocument doc = Parse(r, "read", _list);
        return _itemType = Str(doc.RootElement, "ListItemEntityTypeFullName") ?? throw new BoardStorageException($"SharePoint did not say what kind of items the list \"{_list}\" holds.");
    }

    /// <summary>On the first write: the list and its text column are made when they are not there (the account needs the right to manage lists).</summary>
    private async Task Provision(CancellationToken ct)
    {
        if (_provisioned) return;
        Reply list = await Send(new(HttpMethod.Get, Api(ListRoot + "?$select=ListItemEntityTypeFullName")), "read", _list, StorageLimits.Listing, ct);
        if (list.Status == HttpStatusCode.NotFound)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["__metadata"] = new Dictionary<string, string> { ["type"] = "SP.List" },
                ["BaseTemplate"] = 100,
                ["Title"] = _list,
                ["Description"] = "Repo Tasks board manifest. Do not edit by hand.",
            });
            list = await Send(new(HttpMethod.Post, Api("web/lists"), body, Verbose, Write: true), "create the list", _list, StorageLimits.Listing, ct);
        }
        if (!list.Ok) throw Unexpected(list, "create the list", _list);
        using (JsonDocument doc = Parse(list, "create the list", _list))
            _itemType = Str(doc.RootElement, "ListItemEntityTypeFullName") ?? _itemType;

        // SharePoint's getbyinternalnameortitle answers 400 ("Column '…' does not exist. It may have been deleted by another user."), not 404, for a column that is not there; a filter avoids the quirk:
        // a 200 with an empty result means the column is missing, so it is created, and a non-empty result means it already exists.
        Reply field = await Send(new(HttpMethod.Get, Api(ListRoot + $"/Fields?$filter=InternalName%20eq%20'{ManifestColumn}'&$select=InternalName")), "read the columns of", _list, StorageLimits.Listing, ct);
        if (!field.Ok) throw Unexpected(field, "read the columns of", _list);
        bool columnExists;
        using (JsonDocument doc = Parse(field, "read the columns of", _list)) columnExists = Results(doc).Any();
        if (!columnExists)
        {
            string xml = $"<Field Type=\"Note\" DisplayName=\"{ManifestColumn}\" Name=\"{ManifestColumn}\" StaticName=\"{ManifestColumn}\" NumLines=\"6\" RichText=\"FALSE\" AppendOnly=\"FALSE\" />";
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["parameters"] = new Dictionary<string, object> { ["__metadata"] = new Dictionary<string, string> { ["type"] = "SP.XmlSchemaFieldCreationInformation" }, ["SchemaXml"] = xml, ["Options"] = 8 },
            });
            Reply created = await Send(new(HttpMethod.Post, Api(ListRoot + "/Fields/createfieldasxml"), body, Verbose, Write: true), "add a column to the list", _list, StorageLimits.Listing, ct);
            if (!created.Ok) throw Unexpected(created, "add a column to the list", _list);
        }
        _provisioned = true;
    }

    // ---- requests --------------------------------------------------------------------------------------------------------------------------

    private sealed record Req(HttpMethod Method, string Url, byte[]? Body = null, string? ContentType = null, string Accept = Verbose, bool Write = false, Action<HttpRequestMessage>? Headers = null);

    private sealed record Reply(HttpStatusCode Status, byte[] Body, string? ETag, TimeSpan? RetryAfter)
    {
        public bool Ok => (int)Status is >= 200 and < 300;
        public string Text => Body.Length is > 0 and <= 16_384 ? Encoding.UTF8.GetString(Body) : "";
    }

    private static Action<HttpRequestMessage> Override(string method, string ifMatch) => r =>
    {
        r.Headers.TryAddWithoutValidation("X-HTTP-Method", method);
        r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
    };

    /// <summary>
    /// Sends one request (a write carries the request digest). A 429 is waited out as long as SharePoint says, a few times; a 403 that says the digest is no good fetches a new digest once.
    /// Refused sign-ins, redirects, server errors and network failures throw; everything else comes back for the caller to read.
    /// </summary>
    private async Task<Reply> Send(Req req, string what, string subject, long cap, CancellationToken ct, Stream? sink = null)
    {
        int throttled = 0;
        bool digestRetried = false;
        while (true)
        {
            string? digest = req.Write ? await Digest(ct) : null;
            Reply reply = await SendOnce(req, digest, what, subject, cap, ct, sink);

            if (reply.Status == HttpStatusCode.TooManyRequests || (reply.Status == HttpStatusCode.ServiceUnavailable && reply.RetryAfter is not null))
            {
                if (++throttled > MaxThrottleRetries)
                    throw new BoardStorageException($"SharePoint is throttling Repo Tasks (it kept answering {(int)reply.Status}) when trying to {what} \"{subject}\". Try again in a few minutes.");
                TimeSpan wait = reply.RetryAfter ?? TimeSpan.FromSeconds(5);
                await Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MaxRetryWait ? MaxRetryWait : wait, ct);
                continue;
            }
            if (reply.Status == HttpStatusCode.Forbidden && req.Write && !digestRetried && LooksLikeDigestError(reply.Text))
            {
                digestRetried = true;
                _digest = null;
                continue;
            }
            if ((int)reply.Status is >= 300 and < 400)
                throw new BoardStorageException($"SharePoint sent the request to another address ({(int)reply.Status}) when trying to {what} \"{subject}\", which is what an expired sign-in does. Sign in to {_site} again, and check that the site address is the site's own.") { SignInExpired = true };
            if (reply.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)reply.Status >= 500) throw Unexpected(reply, what, subject);
            return reply;
        }
    }

    private async Task<Reply> SendOnce(Req req, string? digest, string what, string subject, long cap, CancellationToken ct, Stream? sink)
    {
        using HttpRequestMessage request = new(req.Method, req.Url);
        request.Headers.TryAddWithoutValidation("Accept", req.Accept);
        if (req.Body is not null || req.Method == HttpMethod.Post)
        {
            request.Content = new ByteArrayContent(req.Body ?? []);
            if (req.ContentType is not null) request.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
        }
        if (digest is not null) request.Headers.TryAddWithoutValidation("X-RequestDigest", digest);
        req.Headers?.Invoke(request);

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);       // the whole exchange, body included: a trickling answer does not hold the sync for ever
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            string? etag = response.Headers.TryGetValues("ETag", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
            TimeSpan? retryAfter = response.Headers.RetryAfter is { } ra ? ra.Delta ?? (ra.Date is { } date ? date - Clock() : null) : null;
            byte[] content;
            if (sink is not null && response.IsSuccessStatusCode)
            {
                if (response.Content.Headers.ContentLength > cap) throw StorageLimits.TooBig(subject, cap);
                await using Stream received = await response.Content.ReadAsStreamAsync(deadline.Token);
                await StorageLimits.ReadCapped(received, sink, cap, subject, deadline.Token);
                content = [];
            }
            else content = await StorageLimits.ReadCapped(response.Content, cap, subject, deadline.Token);
            return new Reply(response.StatusCode, content, etag, retryAfter);
        }
        catch (HttpRequestException e)
        {
            throw new BoardStorageException($"Could not reach SharePoint at {_site}: {e.Message} Check the site address and the network connection.", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new BoardStorageException($"SharePoint at {_site} did not answer in time. Check the network connection and try again.", e);
        }
    }

    /// <summary>The request digest writes need: kept 25 minutes (or less when SharePoint says it lives shorter), fetched from _api/contextinfo.</summary>
    private async Task<string> Digest(CancellationToken ct)
    {
        await _digestLock.WaitAsync(ct);
        try
        {
            if (_digest is not null && Clock() < _digestExpires) return _digest;
            Reply r = await Send(new(HttpMethod.Post, Api("contextinfo")), "get a request digest from", _site, StorageLimits.Listing, ct);
            if (!r.Ok) throw Unexpected(r, "get a request digest from", _site);
            using JsonDocument doc = Parse(r, "get a request digest from", _site);
            if (!doc.RootElement.TryGetProperty("d", out JsonElement d) || !d.TryGetProperty("GetContextWebInformation", out JsonElement info) || Str(info, "FormDigestValue") is not { Length: > 0 } value)
                throw new BoardStorageException($"SharePoint at {_site} did not give a request digest. Check that the address is a SharePoint site and the sign-in is still good.");
            TimeSpan life = DigestLifetime;
            if (info.TryGetProperty("FormDigestTimeoutSeconds", out JsonElement seconds) && seconds.ValueKind == JsonValueKind.Number)
                life = TimeSpan.FromSeconds(Math.Max(0, Math.Min(life.TotalSeconds, seconds.GetDouble() - 300)));
            _digestExpires = Clock() + life;
            return _digest = value;
        }
        finally { _digestLock.Release(); }
    }

    private static bool LooksLikeDigestError(string body) =>
        body.Contains("security validation", StringComparison.OrdinalIgnoreCase) || body.Contains("RequestDigest", StringComparison.OrdinalIgnoreCase) || body.Contains("form digest", StringComparison.OrdinalIgnoreCase);

    // ---- addresses and JSON ----------------------------------------------------------------------------------------------------------------

    private string Api(string tail) => _site + "/_api/" + tail;
    private string FileRoot(string path) => $"web/GetFileByServerRelativeUrl('{LitPath(_folder + "/" + path)}')";
    private static string FolderRoot(string serverRelative) => $"web/GetFolderByServerRelativeUrl('{LitPath(serverRelative)}')";
    private string ListRoot => $"web/lists/GetByTitle('{Esc(_list)}')";
    private string ItemRoot(int id) => ListRoot + $"/items({id})";

    /// <summary>One name inside an OData string literal: quotes doubled, everything else percent-encoded.</summary>
    private static string Esc(string name) => Uri.EscapeDataString(name.Replace("'", "''"));

    /// <summary>A server-relative path inside an OData string literal: each name escaped, the slashes kept.</summary>
    private static string LitPath(string serverRelative) => string.Join('/', serverRelative.Split('/').Select(Esc));

    private static JsonDocument Parse(Reply r, string what, string subject)
    {
        try { return JsonDocument.Parse(r.Body.Length == 0 ? "{}"u8.ToArray() : r.Body); }
        catch (JsonException e) { throw new BoardStorageException($"SharePoint answered with a page instead of data when trying to {what} \"{subject}\". The sign-in has probably expired: sign in to the site again.", e) { SignInExpired = true }; }
    }

    /// <summary>The entity of a verbose answer (inside "d"), or the element itself when it is one already.</summary>
    private static string? EtagOf(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("d", out JsonElement d)) e = d;
        if (Str(e, "ETag") is { Length: > 0 } etag) return etag;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("__metadata", out JsonElement m) ? Str(m, "etag") : null;
    }

    private static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("d", out JsonElement d) && d.ValueKind == JsonValueKind.Object) e = d;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static IEnumerable<JsonElement> Results(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("d", out JsonElement d) && d.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array ? results.EnumerateArray().ToList() : [];

    private BoardStorageException Unexpected(Reply r, string what, string subject)
    {
        int code = (int)r.Status;
        string detail = ErrorMessage(r) is { } m ? $" (\"{m}\")" : "";
        if (r.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new BoardStorageException($"SharePoint refused the request ({code}){detail} when trying to {what} \"{subject}\". Sign in to {_site} again, and check that your account may read and write the folder \"{_folder}\".") { SignInExpired = true };
        if (code >= 500)
            return new BoardStorageException($"SharePoint had a problem ({code}){detail} when trying to {what} \"{subject}\". Try again in a moment.");
        return new BoardStorageException($"SharePoint answered {code}{detail} when trying to {what} \"{subject}\", which was not expected. Check the site address, the folder \"{_folder}\" and your permissions.");
    }

    /// <summary>The message SharePoint gives in a JSON error, short enough for a toast.</summary>
    private static string? ErrorMessage(Reply r)
    {
        if (r.Text.Length == 0) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(r.Text);
            if (doc.RootElement.TryGetProperty("error", out JsonElement error) && error.TryGetProperty("message", out JsonElement message) && message.TryGetProperty("value", out JsonElement value) && value.GetString() is { Length: > 0 } text)
                return text.Length > 200 ? text[..200] + "…" : text;
        }
        catch (JsonException) { }
        return null;
    }
}
