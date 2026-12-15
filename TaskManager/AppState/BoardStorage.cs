using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoardSync;
using BoardSync.PublicDTOs;
using OpenSpecStore;
using OpenSpecStore.PublicDTOs;

namespace TaskManager.AppState;

/// <summary>
/// One setting a provider needs. <paramref name="OnThisComputer"/>: kept per computer in the app's data folder, never in the repository (keys and
/// secrets); otherwise it is the address and goes into the project's settings in the repository, so the next computer learns it from git.
/// <paramref name="Secret"/>: a password input, never shown back, protected for the current user.
/// </summary>
public sealed record StorageField(string Key, string Label, string Placeholder = "", bool Secret = false, bool Optional = false, bool OnThisComputer = false);

/// <summary>
/// A kind of connected storage: what it is called, the fields the settings ask for and how to open an <see cref="IBoardStorage"/> from the saved
/// values. The Settings page renders everything from this, so a new provider (SharePoint, Azure Blob, Google Drive) is one more descriptor.
/// </summary>
public sealed record StorageProvider(string Id, string Name, string Hint, IReadOnlyList<StorageField> Fields, Func<IReadOnlyDictionary<string, string>, IBoardStorage> Open);

/// <summary>The project's saved choice: which provider and the address values kept in the repository (<c>x-rtm.boardStorage</c> in openspec/config.yaml).</summary>
public sealed record BoardStorageConfig(string Provider, IReadOnlyDictionary<string, string> Values);

public static class StorageProviders
{
    public static readonly StorageProvider S3 = new("s3", "S3-compatible (Cloudflare R2, Amazon S3, MinIO)",
        "The endpoint is the account's S3 address, like https://<account>.r2.cloudflarestorage.com. The key is kept on this computer only, never in the repository.",
        [
            new("endpoint", "Endpoint", "https://<account>.r2.cloudflarestorage.com"),
            new("bucket", "Bucket", "board"),
            new("prefix", "Prefix", "optional, a folder in the bucket", Optional: true),
            new("accessKey", "Access key ID", OnThisComputer: true),
            new("secretKey", "Secret access key", Secret: true, OnThisComputer: true),
        ],
        v => BoardSyncApi.S3Storage(v["endpoint"].Trim(), v["bucket"].Trim(), v.GetValueOrDefault("prefix"), v["accessKey"].Trim(), v["secretKey"].Trim()));

    public static readonly StorageProvider Folder = new("folder", "Folder",
        "Any folder: a network share, a folder another program syncs. Everyone who opens this project uses the same path.",
        [new("path", "Path", @"\\server\share\board")],
        v => BoardSyncApi.FolderStorage(v["path"].Trim()));

    /// <summary>
    /// #wi272: a folder of a SharePoint document library, reached with the user's own signed-in session. The site URL and the library folder live in the repository (no key, no secret): the session is
    /// on this computer, established in the sign-in window (<see cref="SharePointSignIn"/>) and kept there, not in the project's settings. <see cref="SharePointSession"/> is the running app's live
    /// sessions, wired once at registration in Program.cs; <c>Open</c> uses the cached session for the site's host and asks the user to sign in when there is none (the window is opened by the Sign in button).
    /// </summary>
    public static readonly StorageProvider SharePoint = new("sharepoint", "SharePoint",
        "Sign in to your own SharePoint in the window that opens; the board is kept in the library folder you give, as you. Nothing is stored in the repository but the site address and the folder.",
        [
            new("site", "Site address", "https://<tenant>.sharepoint.com/sites/<site>"),
            new("folder", "Library folder", "/sites/<site>/Shared Documents/rtm"),
        ],
        v =>
        {
            string site = v["site"].Trim();
            HttpMessageHandler? handler = SharePointSession?.Invoke(site);
            if (handler is null)
                throw new BoardStorageException($"Not signed in to SharePoint. Open Settings, Board storage and choose \u201cSign in\u201d to sign in to {site}.");
            return BoardSyncApi.SharePointStorage(site, v["folder"].Trim(), null, handler);
        });

    /// <summary>
    /// The running app's live SharePoint sessions: given a site address it returns the authenticated handler for that tenant host, or null when there is none yet. Wired once at registration in Program.cs
    /// to <see cref="SharePointSignIn.TryGetHandler"/>. Null until then (and in tests that do not sign in), so <see cref="SharePoint"/>'s <c>Open</c> asks for a sign-in rather than opening nothing.
    /// </summary>
    public static Func<string, HttpMessageHandler?>? SharePointSession { get; set; }

    public static IReadOnlyList<StorageProvider> Builtin { get; } = [S3, Folder, SharePoint];
}

/// <summary>
/// What the repository's settings ask for, shown to the user before anything happens: <paramref name="Line"/> is the question, <paramref name="Detail"/> says
/// plainly where the board would go (a network share on a host; an S3 host, bucket and prefix).
/// </summary>
public sealed record StorageProposal(string Name, string Summary, string? Detail)
{
    public string Line => $"This project asks to keep its board in step through: {Name}  {Summary}. Allow it on this computer?";
}

/// <summary>
/// The rules for an address and the words for it. Only strings and paths are looked at: nothing here opens a file, a folder or a connection, so the rules
/// can run on a repository's proposal before the user has allowed it.
/// </summary>
internal static class AddressRules
{
    internal const string ProviderS3 = "s3", ProviderFolder = "folder", ProviderSharePoint = "sharepoint";

    /// <summary>Why this address cannot be used (what to change), or null. Empty values are not judged: they are "not filled in yet".</summary>
    internal static string? Validate(string root, string providerId, IReadOnlyDictionary<string, string> v) => providerId switch
    {
        ProviderFolder => v.TryGetValue("path", out string? path) ? Folder(root, path.Trim()) : null,
        ProviderS3 => S3(v.GetValueOrDefault("endpoint")?.Trim(), v.GetValueOrDefault("bucket")?.Trim(), v.GetValueOrDefault("prefix")?.Trim()),
        ProviderSharePoint => SharePoint(v.GetValueOrDefault("site")?.Trim(), v.GetValueOrDefault("folder")?.Trim()),
        _ => null,
    };

    private static string? Folder(string root, string path)
    {
        if (path.Length == 0) return null;
        if (!Path.IsPathFullyQualified(path))
            return $"The folder \"{path}\" is not an absolute path. Use the whole path, like C:\\boards\\project or \\\\server\\share\\board: a relative path would depend on where the app was started, so it is refused.";
        string full, board, git;
        try
        {
            full = Path.GetFullPath(path);
            board = Path.GetFullPath(Path.Combine(root, "openspec", "changes"));
            git = Path.GetFullPath(Path.Combine(root, ".git"));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return $"The folder \"{path}\" is not a valid path."; }
        if (Same(full, board) || Inside(full, board)) return $"The folder \"{path}\" is inside this project's board (openspec/changes): the board cannot be kept in itself. Choose a folder outside the project.";
        if (Inside(board, full)) return $"The folder \"{path}\" contains this project's board (openspec/changes): the board cannot be kept in a folder that holds it. Choose a folder outside the project.";
        if (Same(full, git) || Inside(full, git)) return $"The folder \"{path}\" is inside the repository's .git folder. Choose a folder outside the project.";
        return null;
    }

    private static string? S3(string? endpoint, string? bucket, string? prefix)
    {
        if (!string.IsNullOrEmpty(endpoint))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                return $"\"{endpoint}\" is not a web address. Use the storage's endpoint, for example https://<account>.r2.cloudflarestorage.com.";
            if (uri.UserInfo.Length > 0 || endpoint.Contains('@'))
                return "The endpoint must not contain a user name or key (https://key:secret@host). Remove it: the keys are entered in their own boxes and stay on this computer.";
            if (endpoint.Contains('?') || endpoint.Contains('#'))
                return "The endpoint must not contain a query (?...) or a fragment (#...). Use only the address, like https://<account>.r2.cloudflarestorage.com.";
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                return $"The endpoint \"{endpoint}\" uses http, which sends the board unencrypted. Use https:// (http is accepted only for localhost).";
        }
        foreach ((string label, string? value) in new[] { ("bucket", bucket), ("prefix", prefix) })
            foreach (string segment in (value ?? "").Split('/', '\\'))
                if (segment is "." or "..") return $"The {label} \"{value}\" has a \"{segment}\" part, which is not allowed. Use plain names.";
        return null;
    }

    private static string? SharePoint(string? site, string? folder)
    {
        if (!string.IsNullOrEmpty(site))
        {
            if (!Uri.TryCreate(site, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                return $"\"{site}\" is not a web address. Use the SharePoint site's address, for example https://<tenant>.sharepoint.com/sites/<site>.";
            if (uri.UserInfo.Length > 0 || site.Contains('@'))
                return "The site address must not contain a user name or password. You sign in to the site in the browser window instead.";
            if (site.Contains('?') || site.Contains('#'))
                return "The site address must be an address only, without a query (?...) or a fragment (#...).";
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                return $"The site address \"{site}\" uses plain http, which sends the board in clear text. Use an https address (http is only accepted for localhost).";
        }
        if (!string.IsNullOrEmpty(folder))
        {
            string rel = folder.Trim('/');
            if (rel.Length == 0) return "The library folder is empty. Use the folder's server-relative path, for example /sites/<site>/Shared Documents/rtm.";
            foreach (string part in rel.Split('/'))
                if (part.Length == 0 || part is "." or ".." || part.Contains('\\'))
                    return $"The library folder \"{folder}\" has an empty, \".\" or \"..\" part or a backslash. Use plain names separated by single slashes.";
        }
        return null;
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Comparison);

    /// <summary>True when <paramref name="inner"/> lies below <paramref name="outer"/>.</summary>
    private static bool Inside(string inner, string outer) => inner.StartsWith(outer.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, Comparison);

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>One value in a form that does not change with spelling, so the same address always has the same hash.</summary>
    internal static string Normalise(string providerId, string key, string value)
    {
        value = value.Trim();
        switch (providerId, key)
        {
            case (ProviderS3, "endpoint"): return value.TrimEnd('/').ToLowerInvariant();
            case (ProviderS3, "prefix"): return value.Trim('/');
            case (ProviderSharePoint, "site"): return value.TrimEnd('/').ToLowerInvariant();
            case (ProviderSharePoint, "folder"): return value.Trim('/');
            case (ProviderFolder, "path"):
                try { return Path.IsPathFullyQualified(value) ? Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant() : value; }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return value; }
            default: return value;
        }
    }

    /// <summary>Provider and every address value, normalised: what an approval and a key's binding are about.</summary>
    internal static string Hash(string providerId, IReadOnlyDictionary<string, string> values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId + "\n" + string.Join("\n", values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Key + "=" + Normalise(providerId, v.Key, v.Value)))))).ToLowerInvariant();

    internal static StorageProposal Describe(StorageProvider provider, IReadOnlyDictionary<string, string> v)
    {
        string name = provider.Name.Split(" (")[0];
        if (provider.Id == ProviderFolder)
        {
            string path = v.GetValueOrDefault("path", "").Trim();
            string? host = path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ? path.TrimStart('\\', '/').Split('\\', '/')[0] : null;
            return new(name, path, host is null ? "The board would be kept in that folder on this computer." : $"That is a network share on {host}: Windows connects to {host} and signs in to it as you, and the whole board is sent there.");
        }
        if (provider.Id == ProviderS3)
        {
            string endpoint = v.GetValueOrDefault("endpoint", "").Trim(), bucket = v.GetValueOrDefault("bucket", "").Trim(), prefix = v.GetValueOrDefault("prefix", "").Trim();
            string host = Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) ? uri.Host : endpoint;
            return new(name, $"address {endpoint}, bucket {bucket}, prefix {(prefix.Length == 0 ? "(none)" : prefix)}",
                $"The board would be sent to the host {host}, into the bucket \"{bucket}\", under the prefix \"{(prefix.Length == 0 ? "(none)" : prefix)}\", signed with this computer's key.");
        }
        if (provider.Id == ProviderSharePoint)
        {
            string site = v.GetValueOrDefault("site", "").Trim(), folder = v.GetValueOrDefault("folder", "").Trim();
            string host = Uri.TryCreate(site, UriKind.Absolute, out Uri? uri) ? uri.Host : site;
            return new(name, $"site {site}, folder {(folder.Length == 0 ? "(none)" : folder)}",
                $"The board would be kept on the SharePoint host {host}, in the folder \"{(folder.Length == 0 ? "(none)" : folder)}\", as you — through your own SharePoint sign-in in the browser window. No key is stored.");
        }
        return new(name, string.Join(", ", v.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key} {x.Value}")), null);
    }
}

/// <summary>
/// How the app reads and writes its own small files in the data folder (credentials.json, approval.json, edited-in-app.txt, device-id, the server's write log).
/// Another handle on such a file (the sync reading it on another thread, the settings page, a virus scanner) must not break a save: readers share
/// read, write and delete, and the atomic write retries a few times with a growing delay before it gives up with an <see cref="IOException"/> or
/// <see cref="UnauthorizedAccessException"/> the caller turns into a message.
/// </summary>
internal static class DataFile
{
    private const int Attempts = 8;

    private static void Pause(int attempt) => Thread.Sleep(15 * (attempt + 1));   // 15, 30, ... 105 ms: about half a second in all

    /// <summary>The whole text, or null when there is no such file. A file that stays locked throws after a few short tries.</summary>
    public static string? ReadText(string file)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using StreamReader reader = new(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 3) { Thread.Sleep(10 * (attempt + 1)); }
        }
    }

    /// <summary>The non-empty lines of the file; none when there is no such file.</summary>
    public static string[] ReadLines(string file) =>
        ReadText(file)?.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray() ?? [];

    /// <summary>Writes a temp file and moves it over the target, again after a short while when something has the target open.</summary>
    public static void WriteAtomic(string file, string text)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try { File.WriteAllText(temp, text); File.Move(temp, file, overwrite: true); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < Attempts - 1) { Pause(attempt); }
            }
        }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Deletes the file (nothing to do when it is not there), trying again when something has it open; a file that stays locked throws.</summary>
    public static void Delete(string file)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { File.Delete(file); return; }
            catch (DirectoryNotFoundException) { return; }   // no folder, no file: nothing to delete (and nothing to wait for)
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < Attempts - 1) { Pause(attempt); }
        }
    }
}

/// <summary>
/// Per project: whether the board is shared through a connected storage, with which provider, and the values it needs.
/// The provider and its address live in the repository (openspec/config.yaml, <c>x-rtm.boardStorage</c>) and are only a PROPOSAL there: nothing is opened,
/// touched or sent until this computer has approved that exact provider and address (approval.json in the project's folder, a hash over both). Choosing or
/// changing the storage in this app's settings approves what was just saved. Keys and secrets live under the app's data folder, per computer and per project,
/// all protected with the Windows per-user protection (DPAPI) and bound to the address they were entered for (credentials.json holds that address' hash):
/// when the address changes underneath, the keys count as not set.
/// Nothing is created in the data folder until a value is saved or a sync runs.
/// </summary>
public sealed class BoardStorageSettings(string dataFolder, IReadOnlyList<StorageProvider> providers)
{
    private const string Section = "boardStorage";
    private readonly object files = new();   // this process's reads and writes of a project's credentials.json and approval.json take turns
    private const string UnreadableMessage = "The board storage settings in config.yaml could not be read. Choose \"This folder only\" and connect again, or fix the file.";

    public string DataFolder { get; } = dataFolder;
    public IReadOnlyList<StorageProvider> Providers { get; } = providers;

    /// <summary>Raised after a setting was saved.</summary>
    public event Action? Changed;

    public StorageProvider? Find(string id) => Providers.FirstOrDefault(p => p.Id == id);

    private static string ConfigFile(string root) => OpenSpecStoreApi.ConfigFile(root);

    // ── the repository's part ──

    private sealed record ConfigRead(BoardStorageConfig? Config, bool Unreadable);

    /// <summary>The section as written: none, readable, or unreadable (an empty or malformed provider, a section that is not a flat list of values, anything unexpected).</summary>
    private static ConfigRead ReadConfig(string root)
    {
        // The store reads the file sharing read, write and delete, so a writer is never locked out; a file that stays busy is as it was a moment ago:
        // a read that collides with a write never disconnects the project or hides the switch.
        string file = ConfigFile(root);
        ReadCounts.AddOrUpdate(file, 1, (_, n) => n + 1);
        ConfigSection<Dictionary<string, string?>> section = OpenSpecStoreApi.ReadConfigSection<Dictionary<string, string?>>(Section, root);
        if (section.Unavailable) return LastRead.GetValueOrDefault(file) ?? new(null, true);
        ConfigRead read = Parse(section);
        LastRead[file] = read;
        return read;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConfigRead> LastRead = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ReadCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test seam: how many times this project's config.yaml was read by these settings (per file, so tests running side by side do not meet).</summary>
    internal static int ConfigReads(string root) => ReadCounts.GetValueOrDefault(ConfigFile(root));

    /// <summary>
    /// Everything the Settings section draws, from one read of config.yaml: the page keeps it until something changes (a setting is saved, a sync pass ends) and draws from it,
    /// so a redraw reads no file. <see cref="Values"/> are the fields as shown (a secret is never shown back: null); <see cref="IsSet"/> says which fields hold a value.
    /// </summary>
    public sealed record StorageView(BoardStorageConfig? Config, bool Unreadable, IReadOnlyDictionary<string, string?> Values, IReadOnlySet<string> IsSet, bool SyncAttachments);

    /// <summary>The settings of a project as the Settings section draws them: one read of config.yaml and one of the credentials.</summary>
    public StorageView View(string root)
    {
        ConfigRead read = ReadConfig(root);
        Dictionary<string, string?> values = [];
        HashSet<string> set = [];
        if (read.Config is { } config && Find(config.Provider) is { } provider)
        {
            string? hash = AddressRules.Hash(provider.Id, AddressValues(provider, config));
            Credentials mine = LoadComputer(root);
            foreach (StorageField f in provider.Fields)
            {
                string? v = f.OnThisComputer
                    ? mine.Address is not null && mine.Address == hash && mine.Protected.TryGetValue(f.Key, out string? sealedValue) ? Unprotect(sealedValue) : null
                    : config.Values.GetValueOrDefault(f.Key);
                values[f.Key] = f.Secret ? null : v;
                if (v is { Length: > 0 }) set.Add(f.Key);
            }
        }
        bool attachments = !string.Equals(read.Config?.Values.GetValueOrDefault(AttachmentsKey)?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        return new StorageView(read.Config, read.Unreadable, values, set, attachments);
    }

    /// <summary>The section's values: no section is "this folder only"; a section the store could not read, an empty provider, or one that is not a flat list of values is unreadable.</summary>
    private static ConfigRead Parse(ConfigSection<Dictionary<string, string?>> section)
    {
        if (section.Problem is not null) return new(null, true);   // a repository's file never stops the app: whatever went wrong, the section counts as unreadable
        if (section.Value is not { } values || !values.Remove("provider", out string? provider)) return new(null, false);
        if (string.IsNullOrWhiteSpace(provider)) return new(null, true);
        return new(new BoardStorageConfig(provider.Trim(), values.Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value!)), false);
    }

    /// <summary>The saved choice, or null for "this folder only" (also when the section cannot be read: see <see cref="Unreadable"/>).</summary>
    public BoardStorageConfig? Config(string root) => ReadConfig(root).Config;

    /// <summary>True when config.yaml has a board-storage section that cannot be read.</summary>
    public bool Unreadable(string root) => ReadConfig(root).Unreadable;

    /// <summary>Chooses connected storage with this provider (values of the same name are kept when the provider changes, but only from a choice this computer allowed). Approves what is saved.</summary>
    public (bool Success, string Message) Connect(string root, string providerId)
    {
        if (Find(providerId) is not { } provider) return (false, $"Unknown storage \"{providerId}\"");
        BoardStorageConfig? old = Config(root);
        bool trusted = old is not null && Find(old.Provider) is { } oldProvider && IsApproved(root, oldProvider, AddressValues(oldProvider, old));
        Dictionary<string, string> values = new() { ["provider"] = provider.Id };
        if (trusted)
        {
            foreach (StorageField f in provider.Fields.Where(f => !f.OnThisComputer))
                if (old!.Values.GetValueOrDefault(f.Key) is { Length: > 0 } v) values[f.Key] = v;
            if (old!.Values.TryGetValue(AttachmentsKey, out string? off)) values[AttachmentsKey] = off;   // the switch is the project's, whichever provider carries it
        }
        if (!trusted || old!.Provider != provider.Id) ForgetCredentials(root);   // the keys of another provider, or of a storage this computer never allowed, are not kept
        (bool ok, string message) = Save(root, values);
        if (ok && !TryApprove(root, out string? failure)) return (false, failure!);
        if (ok) Changed?.Invoke();
        return (ok, message);
    }

    /// <summary>Back to "this folder only": the section goes from the repository; this computer's approval and keys for the project go too.</summary>
    public (bool Success, string Message) Disconnect(string root)
    {
        (bool ok, string message) = WriteSection(root, null);
        if (ok) { ForgetCredentials(root); ForgetApproval(root); Changed?.Invoke(); }
        return (ok, message);
    }

    /// <summary>Saves one value: an address value into the repository, a key or secret onto this computer. Empty removes it. Refused while the saved storage is only a proposal.</summary>
    public (bool Success, string Message) SetValue(string root, string key, string? value)
    {
        if (Config(root) is not { } config || Find(config.Provider) is not { } provider) return (false, "This project is not connected to a storage");
        if (provider.Fields.FirstOrDefault(f => f.Key == key) is not { } field) return (false, $"{provider.Name} has no setting \"{key}\"");
        if (!IsApproved(root, provider, AddressValues(provider, config))) return (false, "This storage is only proposed by the repository. Allow it first, or choose \"This folder only\" and connect again.");
        string clean = (value ?? "").Trim();
        if (field.OnThisComputer)
        {
            try { SaveComputer(root, field, clean); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "The " + field.Label.ToLowerInvariant() + " could not be saved on this computer: " + e.Message); }
            Changed?.Invoke();
            return (true, "");
        }
        string? before = AddressHash(root);
        Dictionary<string, string> values = new(config.Values) { ["provider"] = config.Provider };
        if (clean.Length == 0) values.Remove(key); else values[key] = clean;
        (bool ok, string message) = Save(root, values);
        if (!ok) return (ok, message);
        string? after = AddressHash(root);
        if (before is not null && after is not null) RebindCredentials(root, before, after);   // an address edited here takes this computer's keys along
        if (!TryApprove(root, out string? approvalFailure)) return (false, approvalFailure!);
        Changed?.Invoke();
        return (true, Evaluate(root) is { Proposal: null, Problem: { } refused } ? refused : "");   // saved, and told when the address cannot be used as it is
    }

    /// <summary>Writes the section. The store is told what is on disk now first (a pull since its last read is no conflict), and a file another reader or writer has just now is tried again a few times; a failure is a message, never an exception.</summary>
    private static (bool Success, string Message) WriteSection(string root, Dictionary<string, object>? values)
    {
        string file = ConfigFile(root);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                OpenSpecStoreApi.ReadText(file);
                return OpenSpecStoreApi.WriteConfigSection(Section, values, repoRoot: root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 7) return (false, "The settings file could not be written: " + e.Message);
                Thread.Sleep(15 * (attempt + 1));
            }
        }
    }

    private (bool Success, string Message) Save(string root, Dictionary<string, string> values)
    {
        Dictionary<string, string>? was = Complete(Config(root));
        (bool ok, string message) = WriteSection(root, values.ToDictionary(v => v.Key, v => v.Key == AttachmentsKey && v.Value == "false" ? (object)false : v.Value));   // the writer quotes the text "false"; the file says a plain false
        if (ok && was is not null) ProposeAddress(root, values, was);
        return (ok, message);
    }

    /// <summary>The address part of a saved choice (provider and its repository fields) when every field it needs is filled in; null for none or an address still being typed.</summary>
    private Dictionary<string, string>? Complete(BoardStorageConfig? config)
    {
        if (config is null || Find(config.Provider) is not { } provider) return null;
        if (provider.Fields.Any(f => !f.OnThisComputer && !f.Optional && string.IsNullOrEmpty(config.Values.GetValueOrDefault(f.Key)))) return null;
        return AddressOf(provider, config.Values);
    }

    private static Dictionary<string, string> AddressOf(StorageProvider provider, IReadOnlyDictionary<string, string> values)
    {
        Dictionary<string, string> address = new() { ["provider"] = provider.Id };
        foreach (StorageField f in provider.Fields.Where(f => !f.OnThisComputer && !f.Secret)) address[f.Key] = values.GetValueOrDefault(f.Key) ?? "";
        return address;
    }

    /// <summary>
    /// A storage that was in use moved: the address now in config.yaml goes to the project's log as a proposal (<c>storage-address-proposed</c>): the provider and the provider's repository fields, empty when unset. Never a key, a secret or the approval:
    /// another computer reads it as something to be asked about, not as something allowed. A first connection (no complete address before) proposes nothing: the only computers that could read the event
    /// through that storage are connected to it already, so it would only be a change every one of them receives for nothing.
    /// </summary>
    private void ProposeAddress(string root, Dictionary<string, string> values, Dictionary<string, string> was)
    {
        if (!values.TryGetValue("provider", out string? id) || Find(id) is not { } provider) return;
        Dictionary<string, string> address = AddressOf(provider, values);
        if (address.Count == was.Count && address.All(a => was.GetValueOrDefault(a.Key) == a.Value)) return;   // the address did not move (a key, the attachments switch)
        global::WorkItems.WorkItemsApi.StorageAddressProposed(root, address);
    }

    // ── this computer's part: the approval ──

    /// <summary>This project's folder in the app's data folder: the engine's state, the keys, the approval, what the sync keeps for the user.</summary>
    public string ProjectFolder(string root) =>
        Path.Combine(DataFolder, "sync", Slug(Path.GetFileName(root.TrimEnd('\\', '/'))) + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SettingsStore.Key(root))))[..8].ToLowerInvariant());

    public string StateFolder(string root) => Path.Combine(ProjectFolder(root), "state");

    /// <summary>The state of the attachments sync: its own folder, never the board's (the engine keeps one manifest state per synced folder).</summary>
    public string AttachmentsStateFolder(string root) => Path.Combine(ProjectFolder(root), "state-attachments");

    /// <summary>Where this project's chats are kept (#wi247): <c>chats/&lt;the project's key&gt;</c> in the data folder, never the repository and never the connected storage: chats stay on the computer that ran them.</summary>
    public string ChatsFolder(string root) => Path.Combine(DataFolder, "chats", Path.GetFileName(ProjectFolder(root)));

    /// <summary>The chats' trash (pruned chats, <c>trash/&lt;stamp&gt;</c>), and the state an earlier version's chats sync left there. Chats are no longer synced.</summary>
    public string ChatsStateFolder(string root) => Path.Combine(ProjectFolder(root), "state-chats");

    /// <summary>
    /// Whether the project's attachments folder syncs beside the board (the switch "Sync attachments too"). On unless <c>attachments: false</c> stands under
    /// <c>x-rtm.boardStorage</c>. It is no part of the address, so turning it off or on never asks for an approval again.
    /// </summary>
    public bool SyncAttachments(string root) => !string.Equals(Config(root)?.Values.GetValueOrDefault(AttachmentsKey)?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    private const string AttachmentsKey = "attachments";

    /// <summary>
    /// What the sync remembers (state.json, the merge bases, what it saw) is about one storage. When the address changed since the last sync, that memory
    /// is wrong for the new storage (a file that is not there would be taken for one deleted there), so it is dropped, for the board and the attachments both: the next sync is a first
    /// connection. The trash and the backups are the user's and stay. The address the memory is about is kept in state-address.txt beside the state folders; state with no such file is
    /// from a version before it and is taken to belong to the address now saved. Called before a sync of an approved, complete setting only.
    /// </summary>
    public void KeepStateForThisAddress(string root)
    {
        if (AddressHash(root) is not { } hash) return;
        string marker = Path.Combine(ProjectFolder(root), "state-address.txt");
        try
        {
            lock (files)
            {
                string? before = DataFile.ReadText(marker)?.Trim();
                if (before == hash) return;
                if (before is not null) { ForgetSyncState(StateFolder(root)); ForgetSyncState(AttachmentsStateFolder(root)); ForgetSyncState(ChatsStateFolder(root)); }
                Directory.CreateDirectory(ProjectFolder(root));
                DataFile.WriteAtomic(marker, hash);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the next sync tries again; a sync with the old memory is what happened before this existed
    }

    /// <summary>Drops what a sync remembers in its state folder (what it synced, the merge bases, what it saw, the deletion count); the trash and the backups stay. The next sync is a first connection.</summary>
    public static void ForgetSyncState(string stateFolder)
    {
        foreach (string file in new[] { "state.json", "seen.json", "pending.json", "deletions.json" }) DataFile.Delete(Path.Combine(stateFolder, file));
        if (Directory.Exists(Path.Combine(stateFolder, "base"))) Directory.Delete(Path.Combine(stateFolder, "base"), true);
    }

    /// <summary>Turns "Sync attachments too" on or off for the project. Off is written as <c>attachments: false</c>; on removes the line. Needs a connected storage; asks nothing of the approval, which is about the address.</summary>
    public (bool Success, string Message) SetSyncAttachments(string root, bool on)
    {
        if (Config(root) is not { } config) return (false, "This project is not connected to a storage");
        Dictionary<string, string> values = new(config.Values) { ["provider"] = config.Provider };
        if (on) values.Remove(AttachmentsKey); else values[AttachmentsKey] = "false";
        (bool ok, string message) = Save(root, values);
        if (ok) Changed?.Invoke();
        return (ok, message);
    }

    private static string Slug(string name) => new([.. name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);

    private string ApprovalFile(string root) => Path.Combine(ProjectFolder(root), "approval.json");

    private static Dictionary<string, string> AddressValues(StorageProvider provider, BoardStorageConfig config)
    {
        Dictionary<string, string> values = [];
        foreach (StorageField f in provider.Fields.Where(f => !f.OnThisComputer))
            if (config.Values.GetValueOrDefault(f.Key) is { } v && v.Trim().Length > 0) values[f.Key] = v.Trim();
        return values;
    }

    /// <summary>The hash of the saved provider and address, or null when nothing (usable) is saved.</summary>
    public string? AddressHash(string root) =>
        Config(root) is { } config && Find(config.Provider) is { } provider ? AddressRules.Hash(provider.Id, AddressValues(provider, config)) : null;

    private sealed class Approval { public string? Address { get; set; } }

    private bool IsApproved(string root, StorageProvider provider, IReadOnlyDictionary<string, string> address)
    {
        try
        {
            string? text;
            lock (files) text = DataFile.ReadText(ApprovalFile(root));
            return text is not null && JsonSerializer.Deserialize<Approval>(text)?.Address == AddressRules.Hash(provider.Id, address);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return false; }
    }

    private void ApproveCurrent(string root)
    {
        if (AddressHash(root) is not { } hash) return;
        lock (files)
        {
            Directory.CreateDirectory(ProjectFolder(root));
            DataFile.WriteAtomic(ApprovalFile(root), JsonSerializer.Serialize(new Approval { Address = hash }));
        }
    }

    /// <summary>Approves what is saved; a file that cannot be written is a message, never an exception.</summary>
    private bool TryApprove(string root, out string? failure)
    {
        try { ApproveCurrent(root); failure = null; return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failure = "The approval could not be saved on this computer: " + e.Message; return false; }
    }

    /// <summary>Allows the storage the repository's settings name on this computer: from now on this provider and address may sync.</summary>
    public (bool Success, string Message) Approve(string root)
    {
        if (Config(root) is not { } config || Find(config.Provider) is not { } provider) return (false, "This project is not connected to a storage");
        if (AddressRules.Validate(root, provider.Id, AddressValues(provider, config)) is { } problem) return (false, problem);
        if (!TryApprove(root, out string? failure)) return (false, failure!);
        Changed?.Invoke();
        return (true, "");
    }

    private void ForgetApproval(string root)
    {
        try { lock (files) DataFile.Delete(ApprovalFile(root)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>What the repository's settings ask for when this computer has not allowed it (yet or any more); null when nothing is asked or it is allowed or cannot be asked.</summary>
    public StorageProposal? Proposal(string root) => Evaluate(root).Proposal;

    // ── this computer's part: keys and secrets ──

    private string CredentialsFile(string root) => Path.Combine(ProjectFolder(root), "credentials.json");

    private sealed class Credentials
    {
        public Dictionary<string, string> Plain { get; set; } = [];   // only what an older version wrote: moved to Protected when read
        public Dictionary<string, string> Protected { get; set; } = [];
        public string? Address { get; set; }                          // the address hash these keys were entered for
    }

    /// <summary>The file's content; a file that is not there or is not ours counts as empty. <paramref name="strict"/>: a file that cannot be read (something holds it) throws instead, so a save never starts from "empty" and drops the other keys.</summary>
    private Credentials LoadRaw(string root, bool strict = false)
    {
        try
        {
            string? text;
            lock (files) text = DataFile.ReadText(CredentialsFile(root));
            return text is null ? new() : JsonSerializer.Deserialize<Credentials>(text) ?? new();
        }
        catch (JsonException) { return new(); }
        catch (Exception e) when (!strict && e is IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>The credentials as saved. A file an older version wrote (plain key id, no address) is rewritten protected and bound to the address now saved, which this computer allowed when it entered the keys.</summary>
    private Credentials LoadComputer(string root, bool strict = false)
    {
        lock (files)
        {
            Credentials all = LoadRaw(root, strict);
            if (all.Address is not null || (all.Plain.Count == 0 && all.Protected.Count == 0)) return all;
            if (AddressHash(root) is not { } hash) return all;   // nothing to bind to: the keys wait
            foreach ((string key, string plain) in all.Plain) all.Protected[key] = Protect(plain);
            all.Plain.Clear();
            all.Address = hash;
            try { Directory.CreateDirectory(ProjectFolder(root)); DataFile.WriteAtomic(CredentialsFile(root), JsonSerializer.Serialize(all)); ApproveCurrent(root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return all;
        }
    }

    private void SaveComputer(string root, StorageField field, string value)
    {
        lock (files)
        {
            Credentials all = LoadComputer(root, strict: true);
            string? hash = AddressHash(root);
            if (all.Address != hash) { all.Protected.Clear(); all.Plain.Clear(); all.Address = hash; }   // keys of another address are dropped: entering a key binds the keys to the address now saved
            if (value.Length == 0) all.Protected.Remove(field.Key); else all.Protected[field.Key] = Protect(value);
            Directory.CreateDirectory(ProjectFolder(root));
            DataFile.WriteAtomic(CredentialsFile(root), JsonSerializer.Serialize(all));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(CredentialsFile(root), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The user edited the address in this app: keys that were bound to the old address are bound to the new one.</summary>
    private void RebindCredentials(string root, string before, string after)
    {
        lock (files)
        {
            Credentials all = LoadComputer(root);
            if (all.Address != before || before == after) return;
            all.Address = after;
            try { DataFile.WriteAtomic(CredentialsFile(root), JsonSerializer.Serialize(all)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void ForgetCredentials(string root)
    {
        try { lock (files) DataFile.Delete(CredentialsFile(root)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A value kept on this computer (decrypted), for building the storage; null when it is not set or was entered for another address. The pages never show a secret.</summary>
    public string? ComputerValue(string root, string key)
    {
        Credentials all = LoadComputer(root);
        if (all.Address is null || all.Address != AddressHash(root)) return null;
        return all.Protected.TryGetValue(key, out string? sealedValue) ? Unprotect(sealedValue) : null;
    }

    /// <summary>True when keys are saved for an address other than the one now saved (the address changed underneath them).</summary>
    private bool KeysAreForAnotherAddress(string root)
    {
        Credentials all = LoadComputer(root);
        return all.Protected.Count > 0 && all.Address != AddressHash(root);
    }

    /// <summary>Seals a value for this Windows user (DPAPI); elsewhere it is only encoded, the file being readable by this user only. The S3 secret and the SharePoint session (#wi272) use it.</summary>
    internal static string Protect(string value) =>
        OperatingSystem.IsWindows() ? "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser))
            : "file:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));   // no per-user protection here: the file is readable by this user only

    internal static string? Unprotect(string stored)
    {
        try
        {
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), null, DataProtectionScope.CurrentUser));
            if (stored.StartsWith("file:", StringComparison.Ordinal)) return Encoding.UTF8.GetString(Convert.FromBase64String(stored[5..]));
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { }   // another Windows user or another machine wrote it: it counts as not set
        return null;
    }

    /// <summary>An access key id as any message may show it: only its last four characters.</summary>
    public static string Mask(string id) => id.Length >= 8 ? "…" + id[^4..] : "…";

    /// <summary>Takes this project's key id and secret out of a message (a key id stays as its last four characters).</summary>
    public string Scrub(string root, string text)
    {
        try
        {
            if (text.Length == 0) return text;
            if (ComputerValue(root, "accessKey") is { Length: > 0 } id) text = text.Replace(id, Mask(id), StringComparison.Ordinal);
            if (ComputerValue(root, "secretKey") is { Length: > 0 } secret) text = text.Replace(secret, "…", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
        return text;
    }

    // ── both ──

    /// <summary>The value of a field as the settings show it: the address from the repository, a key from this computer; null for a secret (never shown back).</summary>
    public string? Value(string root, StorageField field) =>
        field.Secret ? null : field.OnThisComputer ? ComputerValue(root, field.Key) : Config(root)?.Values.GetValueOrDefault(field.Key);

    public bool IsSet(string root, string key)
    {
        if (Config(root) is not { } config || Find(config.Provider)?.Fields.FirstOrDefault(f => f.Key == key) is not { } field) return false;
        return (field.OnThisComputer ? ComputerValue(root, key) : config.Values.GetValueOrDefault(key)) is { Length: > 0 };
    }

    private sealed record Evaluation(StorageProvider? Provider, Dictionary<string, string> Address, string? Problem, StorageProposal? Proposal);

    /// <summary>Everything that can be said about the saved choice without this computer's keys: unreadable, unknown, incomplete, refused, or only proposed.</summary>
    private Evaluation Evaluate(string root)
    {
        Dictionary<string, string> address = [];
        try
        {
            ConfigRead read = ReadConfig(root);
            if (read.Unreadable) return new(null, address, UnreadableMessage, null);
            if (read.Config is not { } config) return new(null, address, null, null);
            if (Find(config.Provider) is not { } provider) return new(null, address, $"This project uses \"{config.Provider}\" storage, which this version of the app does not know.", null);
            address = AddressValues(provider, config);
            if (provider.Fields.Any(f => !f.OnThisComputer && !f.Optional && !address.ContainsKey(f.Key))) return new(provider, address, null, null);   // incomplete: the caller says what is missing
            if (AddressRules.Validate(root, provider.Id, address) is { } refused) return new(provider, address, refused, null);
            if (!IsApproved(root, provider, address))
            {
                StorageProposal proposal = AddressRules.Describe(provider, address);
                return new(provider, address, proposal.Line, proposal);
            }
            return new(provider, address, null, null);
        }
        catch (Exception) { return new(null, address, UnreadableMessage, null); }
    }

    private (StorageProvider? Provider, Dictionary<string, string> Values, string? Problem) Resolve(string root)
    {
        Evaluation e = Evaluate(root);
        if (e.Provider is null || e.Problem is not null) return (e.Provider, e.Address, e.Problem);
        try
        {
            Dictionary<string, string> values = new(e.Address);
            foreach (StorageField f in e.Provider.Fields.Where(f => f.OnThisComputer))
                if (ComputerValue(root, f.Key) is { Length: > 0 } v) values[f.Key] = v;
            List<StorageField> missing = [.. e.Provider.Fields.Where(f => !f.Optional && !values.ContainsKey(f.Key))];
            if (missing.Count == 0) return (e.Provider, values, null);
            string names = string.Join(", ", missing.Select(f => f.Label));
            if (!missing.All(f => f.OnThisComputer)) return (e.Provider, values, $"Fill in {names} to start syncing");
            return (e.Provider, values, KeysAreForAnotherAddress(root) ? $"Waiting for {names} for the new address on this computer" : $"Waiting for {names} on this computer");
        }
        catch (Exception) { return (null, [], UnreadableMessage); }
    }

    /// <summary>Why the project cannot sync yet (nothing is allowed here, a value is missing or refused, the file cannot be read), or null when it can or is not connected.</summary>
    public string? Problem(string root) => Resolve(root).Problem;

    /// <summary>The storage to sync with, or why there is none: nothing chosen is (null, null).</summary>
    public (IBoardStorage? Storage, string? Problem) Open(string root)
    {
        (StorageProvider? provider, Dictionary<string, string> values, string? problem) = Resolve(root);
        if (provider is null || problem is not null) return (null, problem);
        try { return (provider.Open(values), null); }
        catch (Exception e) when (e is not OutOfMemoryException) { return (null, Scrub(root, e.Message)); }
    }

    /// <summary>When the project is connected to SharePoint, approved and complete but has no live session yet, the site address to sign in to; null otherwise.</summary>
    public string? SignInSite(string root) =>
        SharePointSite(root) is { } site && StorageProviders.SharePointSession?.Invoke(site) is null ? site : null;

    /// <summary>When the project is connected to SharePoint, approved and complete, its site address; null otherwise.</summary>
    public string? SharePointSite(string root)
    {
        (StorageProvider? provider, Dictionary<string, string> values, string? problem) = Resolve(root);
        if (provider?.Id != AddressRules.ProviderSharePoint || problem is not null) return null;
        string site = values.GetValueOrDefault("site", "").Trim();
        return site.Length > 0 ? site : null;
    }

    /// <summary>This computer's short id, made once and kept in the data folder.</summary>
    public string DeviceId()
    {
        lock (files)
        {
            if (deviceId is not null) return deviceId;
            string file = Path.Combine(DataFolder, "device-id");
            try { if (DataFile.ReadText(file)?.Trim() is { Length: > 0 } existing) return deviceId = existing; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            try { Directory.CreateDirectory(DataFolder); DataFile.WriteAtomic(file, id); return deviceId = id; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return id; }   // not kept this time: the next call tries again
        }
    }

    private string? deviceId;
}
