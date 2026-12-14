using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TaskManager.Tests.Fakes;

/// <summary>
/// An in-memory SharePoint site for tests, no network: the REST calls the provider uses, answering as the real site did in the 14 Dec spike. Files carry an ETag in their metadata only
/// (the $value download has none), Files/add with overwrite=false is refused when the name is taken (400), the manifest list's item enforces If-Match on MERGE (412), and every write needs a
/// request digest from _api/contextinfo. Placeholder addresses only.
/// </summary>
internal sealed partial class FakeSharePoint : HttpMessageHandler
{
    public const string Site = "https://example.sharepoint.com/sites/Team";
    public const string Library = "/sites/Team/Shared Documents";
    public const string Folder = "/sites/Team/Shared Documents/rtm";
    public const string ListTitle = "rtm-manifest";
    public const string Column = "RtmManifest";
    public const string ItemType = "SP.Data.Rtm_x002d_manifestListItem";

    private sealed class FileEntry(byte[] bytes) { public byte[] Bytes = bytes; public Guid Id = Guid.NewGuid(); public int Version = 1; public string ETag => $"\"{{{Id}}},{Version}\""; }
    private sealed class ItemEntry(int id, string text) { public int Id = id; public string Text = text; public int Version = 1; public string ETag => $"\"{Version}\""; }

    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.Ordinal);      // server-relative path
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal) { "/sites/Team", Library };
    private readonly List<ItemEntry> _items = [];
    private readonly HashSet<string> _digests = [];
    private int _nextItemId = 1;
    private int _throttle;
    private int _throttleSeconds;

    public bool ListExists { get; private set; }
    public bool ColumnExists { get; private set; }
    public int DigestsIssued { get; private set; }
    public bool RefuseEverything { get; set; }
    public bool RejectEveryDigest { get; set; }
    public bool MergeReturnsEtag { get; set; } = true;
    public bool OfflineMode { get; set; }
    public bool RedirectEverything { get; set; }
    /// <summary>When set, the next item created also gets a rival item with a lower id, as when two computers create the manifest at once.</summary>
    public bool RivalCreatesFirst { get; set; }
    public List<string> Log { get; } = [];
    public IReadOnlyCollection<string> Folders => _folders;
    public IEnumerable<string> FilePaths => _files.Keys;
    public int ItemCount => _items.Count;
    public string? ManifestText => _items.Count == 0 ? null : _items[0].Text;

    /// <summary>Answers the next <paramref name="count"/> requests (other than for a digest) with 429 and the given Retry-After.</summary>
    public void Throttle(int count, int retryAfterSeconds) { _throttle = count; _throttleSeconds = retryAfterSeconds; }

    /// <summary>Makes every digest handed out so far invalid, as when one expires on the server before the client thinks so.</summary>
    public void ExpireDigests() => _digests.Clear();

    /// <summary>Another computer writes the manifest straight into the list (the version moves on).</summary>
    public void OtherWriterSetsManifest(string text)
    {
        ListExists = ColumnExists = true;
        if (_items.Count == 0) _items.Add(new ItemEntry(_nextItemId++, text));
        else { _items[0].Text = text; _items[0].Version++; }
    }

    public void OtherWriterSetsFile(string serverRelative, byte[] bytes)
    {
        if (_files.TryGetValue(serverRelative, out FileEntry? f)) { f.Bytes = bytes; f.Version++; }
        else _files[serverRelative] = new FileEntry(bytes);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (_files)
        {
            if (OfflineMode) throw new HttpRequestException("No such host is known.");
            return Task.FromResult(Handle(request));
        }
    }

    // ---- routing ----------------------------------------------------------------------------------------------------------------------------

    private HttpResponseMessage Handle(HttpRequestMessage request)
    {
        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        string method = request.Headers.TryGetValues("X-HTTP-Method", out IEnumerable<string>? o) ? o.First() : request.Method.Method;
        Log.Add($"{method} {path}{Uri.UnescapeDataString(request.RequestUri.Query)}");
        if (RedirectEverything) return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://login.example.test/") } };
        if (!path.StartsWith("/sites/Team/_api/", StringComparison.Ordinal)) return Error(HttpStatusCode.NotFound, "Not a SharePoint address.");
        string api = path["/sites/Team/_api/".Length..];

        if (api == "contextinfo")
        {
            if (RefuseEverything) return Error(HttpStatusCode.Forbidden, "Access denied. You do not have permission to perform this action or access this resource.");
            string digest = $"digest-{++DigestsIssued}";
            _digests.Add(digest);
            return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["GetContextWebInformation"] = new JsonObject { ["FormDigestValue"] = digest, ["FormDigestTimeoutSeconds"] = 1800 } } });
        }
        if (_throttle > 0)
        {
            _throttle--;
            HttpResponseMessage busy = Error(HttpStatusCode.TooManyRequests, "Too many requests.");
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(_throttleSeconds));
            return busy;
        }
        if (RefuseEverything) return Error(HttpStatusCode.Forbidden, "Access denied. You do not have permission to perform this action or access this resource.");
        if (request.Method == HttpMethod.Post && api != "contextinfo")
        {
            string? sent = request.Headers.TryGetValues("X-RequestDigest", out IEnumerable<string>? d) ? d.First() : null;
            if (RejectEveryDigest || sent is null || !_digests.Contains(sent))
                return Error(HttpStatusCode.Forbidden, "The security validation for this page is invalid and might be corrupted. Please use your web browser's Back button to try your operation again.");
        }

        if (api == "web") return Json(HttpStatusCode.OK, new JsonObject { ["Title"] = "Team" });
        if (Match(FoldersAdd(), api) is { } fa) return AddFolder(fa.Groups[1].Value);
        if (Match(FilesAdd(), api) is { } add) return AddFile(request, add.Groups[1].Value, add.Groups[2].Value, add.Groups[3].Value == "true");
        if (Match(FolderChildren(), api) is { } kids) return Children(kids.Groups[1].Value, kids.Groups[2].Value);
        if (Match(FileValue(), api) is { } value) return Value(value.Groups[1].Value);
        if (Match(FileEntity(), api) is { } file) return File(request, method, file.Groups[1].Value);
        if (api == "web/lists" && method == "POST") return CreateList();
        if (Match(ListRoute(), api) is { } list) return ListCall(request, method, list.Groups[1].Value, list.Groups[2].Value, Uri.UnescapeDataString(request.RequestUri.Query));
        return Error(HttpStatusCode.NotFound, $"Unknown call {api}");
    }

    private static Match? Match(Regex re, string api) { Match m = re.Match(api); return m.Success ? m : null; }

    [GeneratedRegex(@"^web/Folders/add\('(.*)'\)$")] private static partial Regex FoldersAdd();
    [GeneratedRegex(@"^web/GetFolderByServerRelativeUrl\('(.*)'\)/Files/add\(url='(.*)',overwrite=(true|false)\)$")] private static partial Regex FilesAdd();
    [GeneratedRegex(@"^web/GetFolderByServerRelativeUrl\('(.*)'\)/(Files|Folders)$")] private static partial Regex FolderChildren();
    [GeneratedRegex(@"^web/GetFileByServerRelativeUrl\('(.*)'\)/\$value$")] private static partial Regex FileValue();
    [GeneratedRegex(@"^web/GetFileByServerRelativeUrl\('(.*)'\)$")] private static partial Regex FileEntity();
    [GeneratedRegex(@"^web/lists/GetByTitle\('(.*?)'\)(.*)$")] private static partial Regex ListRoute();

    // ---- files and folders ------------------------------------------------------------------------------------------------------------------

    private HttpResponseMessage AddFolder(string folder)
    {
        string parent = folder[..folder.LastIndexOf('/')];
        if (!_folders.Contains(parent)) return Error(HttpStatusCode.NotFound, "The parent folder does not exist.");
        _folders.Add(folder);
        return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["ServerRelativeUrl"] = folder } });
    }

    private HttpResponseMessage AddFile(HttpRequestMessage request, string folder, string name, bool overwrite)
    {
        if (!_folders.Contains(folder)) return Error(HttpStatusCode.NotFound, "File Not Found.");
        string full = folder + "/" + name;
        byte[] body = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (_files.TryGetValue(full, out FileEntry? existing))
        {
            if (!overwrite) return Error(HttpStatusCode.BadRequest, "The specified name is already in use.");
            existing.Bytes = body;
            existing.Version++;
            return FileJson(HttpStatusCode.OK, existing);
        }
        FileEntry entry = new(body);
        _files[full] = entry;
        return FileJson(HttpStatusCode.OK, entry);
    }

    private HttpResponseMessage Children(string folder, string kind)
    {
        if (!_folders.Contains(folder)) return Error(HttpStatusCode.NotFound, "Folder not found.");
        JsonArray results = [];
        if (kind == "Files")
        {
            foreach ((string full, FileEntry f) in _files.Where(f => f.Key[..f.Key.LastIndexOf('/')] == folder))
                results.Add(new JsonObject { ["Name"] = full[(full.LastIndexOf('/') + 1)..], ["ETag"] = f.ETag });
        }
        else
        {
            foreach (string sub in _folders.Where(f => f.Length > folder.Length + 1 && f.StartsWith(folder + "/", StringComparison.Ordinal) && !f[(folder.Length + 1)..].Contains('/')))
                results.Add(new JsonObject { ["Name"] = sub[(folder.Length + 1)..] });
        }
        return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["results"] = results } });
    }

    private HttpResponseMessage Value(string full) =>
        _files.TryGetValue(full, out FileEntry? f) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(f.Bytes) } : Error(HttpStatusCode.NotFound, "File Not Found.");

    private HttpResponseMessage File(HttpRequestMessage request, string method, string full)
    {
        if (!_files.TryGetValue(full, out FileEntry? f)) return Error(HttpStatusCode.NotFound, "File Not Found.");
        if (method == "DELETE") { _files.Remove(full); return new HttpResponseMessage(HttpStatusCode.OK); }
        if (method == "GET") return FileJson(HttpStatusCode.OK, f);
        return Error(HttpStatusCode.MethodNotAllowed, method);
    }

    private static HttpResponseMessage FileJson(HttpStatusCode status, FileEntry f) =>
        Json(status, new JsonObject { ["d"] = new JsonObject { ["__metadata"] = new JsonObject { ["type"] = "SP.File", ["etag"] = f.ETag }, ["ETag"] = f.ETag } });

    // ---- the manifest list ------------------------------------------------------------------------------------------------------------------

    private HttpResponseMessage CreateList()
    {
        ListExists = true;
        return Json(HttpStatusCode.Created, new JsonObject { ["d"] = new JsonObject { ["Title"] = ListTitle, ["ListItemEntityTypeFullName"] = ItemType } });
    }

    private HttpResponseMessage ListCall(HttpRequestMessage request, string method, string title, string rest, string query)
    {
        if (title != ListTitle || !ListExists) return Error(HttpStatusCode.NotFound, "List does not exist.");
        if (rest == "" && query.Contains("ListItemEntityTypeFullName"))
            return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["ListItemEntityTypeFullName"] = ItemType } });
        if (rest == "/Fields" && method == "GET")   // the provider asks for the column with a $filter; a 200 with an empty result set means it is not there
        {
            JsonArray fields = [];
            if (ColumnExists) fields.Add(new JsonObject { ["InternalName"] = Column });
            return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["results"] = fields } });
        }
        if (rest.StartsWith("/Fields/getbyinternalnameortitle", StringComparison.Ordinal))   // as the real site does: a missing column is a 400 ("does not exist"), not a 404 — which is why the provider uses the filter above
            return ColumnExists ? Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["InternalName"] = Column } }) : Error(HttpStatusCode.BadRequest, $"Column '{Column}' does not exist. It may have been deleted by another user.");
        if (rest == "/Fields/createfieldasxml")
        {
            string xml = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!["parameters"]!["SchemaXml"]!.GetValue<string>();
            if (!xml.Contains("Type=\"Note\"") || !xml.Contains("RichText=\"FALSE\"")) return Error(HttpStatusCode.BadRequest, "Not a plain multiline text column.");
            ColumnExists = true;
            return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["InternalName"] = Column } });
        }
        if (rest == "/items" && method == "GET")
        {
            if (!ColumnExists && query.Contains(Column)) return Error(HttpStatusCode.BadRequest, "Column does not exist.");
            JsonArray results = [];
            foreach (ItemEntry item in _items.OrderBy(i => i.Id).Take(1)) results.Add(ItemJson(item, query.Contains(Column)));
            return Json(HttpStatusCode.OK, new JsonObject { ["d"] = new JsonObject { ["results"] = results } });
        }
        if (rest == "/items" && method == "POST")
        {
            if (!ColumnExists) return Error(HttpStatusCode.BadRequest, "Column does not exist.");
            JsonNode body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
            if (body["__metadata"]?["type"]?.GetValue<string>() != ItemType) return Error(HttpStatusCode.BadRequest, "Wrong item type.");
            if (RivalCreatesFirst) { RivalCreatesFirst = false; _items.Add(new ItemEntry(_nextItemId++, "{\"from\":\"the rival\"}")); }
            ItemEntry created = new(_nextItemId++, body[Column]!.GetValue<string>());
            _items.Add(created);
            return Json(HttpStatusCode.Created, new JsonObject { ["d"] = ItemJson(created, true) });
        }
        Match? one = Regex.Match(rest, @"^/items\((\d+)\)$") is { Success: true } m ? m : null;
        if (one is not null && method is "MERGE" or "DELETE")
        {
            ItemEntry? item = _items.FirstOrDefault(i => i.Id == int.Parse(one.Groups[1].Value));
            if (item is null) return Error(HttpStatusCode.NotFound, "Item does not exist.");
            string ifMatch = request.Headers.TryGetValues("If-Match", out IEnumerable<string>? im) ? im.First() : "";
            if (ifMatch != "*" && ifMatch != item.ETag) return Error(HttpStatusCode.PreconditionFailed, "The request ETag value does not match the item's.");
            if (method == "DELETE") { _items.Remove(item); return new HttpResponseMessage(HttpStatusCode.OK); }
            JsonNode body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
            if (body["__metadata"]?["type"]?.GetValue<string>() != ItemType) return Error(HttpStatusCode.BadRequest, "Wrong item type.");
            item.Text = body[Column]!.GetValue<string>();
            item.Version++;
            HttpResponseMessage done = new(HttpStatusCode.NoContent);
            if (MergeReturnsEtag) done.Headers.TryAddWithoutValidation("ETag", item.ETag);
            return done;
        }
        return Error(HttpStatusCode.NotFound, $"Unknown list call {rest}");
    }

    private static JsonObject ItemJson(ItemEntry item, bool withText)
    {
        JsonObject o = new() { ["__metadata"] = new JsonObject { ["type"] = ItemType, ["etag"] = item.ETag }, ["Id"] = item.Id };
        if (withText) o[Column] = item.Text;
        return o;
    }

    // ---- answers ----------------------------------------------------------------------------------------------------------------------------

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = "-1, Microsoft.SharePoint.Fake", ["message"] = new JsonObject { ["lang"] = "en-US", ["value"] = message } } });
}
