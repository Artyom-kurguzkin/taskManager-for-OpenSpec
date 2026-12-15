using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskManager.Helpers;

namespace TaskManager.AppState;

/// <summary>One cookie of a SharePoint session as the sign-in window gave it. <paramref name="Expires"/> is null for a session cookie (one with no end date of its own).</summary>
public sealed record SessionCookie(string Name, string Value, string Domain, DateTime? Expires = null);

/// <summary>
/// The SharePoint sessions kept on this computer (#wi272), so a sign-in survives a restart the way a browser's does. One file in the data folder, a sealed cookie list per tenant host: sealed for
/// this Windows user (DPAPI) like the S3 secret (<see cref="BoardStorageSettings.Protect"/>); on macOS/Linux, which have no DPAPI, the file is created readable by this user only (0600), as the
/// S3 secret's file is, and is not kept at all when that mode cannot be set. A file that cannot be read, or was sealed by another user or computer, is "no session": it never throws,
/// the user is asked to sign in instead. SharePoint decides whether a kept session is still good; when it refuses one, <see cref="Forget"/> drops it.
/// </summary>
public sealed class SharePointSessionStore(string dataFolder, Func<DateTime>? utcNow = null)
{
    private readonly object _lock = new();
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    public string File { get; } = Path.Combine(dataFolder, "sharepoint-sessions.json");

    /// <summary>The kept cookies for a host that have not reached their end date; null when there is no kept session, or none of its cookies is left.</summary>
    public IReadOnlyList<SessionCookie>? Load(string host)
    {
        lock (_lock)
        {
            if (!Read().TryGetValue(host.ToLowerInvariant(), out string? sealedValue) || BoardStorageSettings.Unprotect(sealedValue) is not { } json) return null;
            try
            {
                List<SessionCookie> live = [.. (JsonSerializer.Deserialize<List<SessionCookie>>(json) ?? []).Where(c => c is { Name.Length: > 0, Value: not null } && !Ended(c))];
                return live.Count > 0 ? live : null;
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>Keeps a host's session, in place of any kept before. Cookies already past their end date are not kept. A failure to write leaves the session for this run only.</summary>
    public void Save(string host, IEnumerable<SessionCookie> cookies)
    {
        List<SessionCookie> keep = [.. cookies.Where(c => !Ended(c))];
        if (keep.Count == 0) { Forget(host); return; }
        lock (_lock)
        {
            Dictionary<string, string> all = Read();
            all[host.ToLowerInvariant()] = BoardStorageSettings.Protect(JsonSerializer.Serialize(keep));
            Write(all);
        }
    }

    /// <summary>Drops a host's kept session (signed out, or SharePoint refused it).</summary>
    public void Forget(string host)
    {
        lock (_lock)
        {
            Dictionary<string, string> all = Read();
            if (all.Remove(host.ToLowerInvariant())) Write(all);
        }
    }

    private bool Ended(SessionCookie c) => c.Expires is { } end && end > DateTime.MinValue && end.ToUniversalTime() <= _now();

    private Dictionary<string, string> Read()
    {
        try
        {
            return DataFile.ReadText(File) is { Length: > 0 } text
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? []
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void Write(Dictionary<string, string> all)
    {
        try
        {
            if (all.Count == 0) { DataFile.Delete(File); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            if (OperatingSystem.IsWindows()) { DataFile.WriteAtomic(File, JsonSerializer.Serialize(all)); return; }
            WriteOwnerOnly(JsonSerializer.Serialize(all));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // not kept: the session still works for this run, and the next run asks to sign in
            AppLog.Logger("SharePoint").LogWarning(e, "The SharePoint session was not kept in {Path}; the next start asks to sign in again", File);
            try { DataFile.Delete(File); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// macOS/Linux: there is no DPAPI, so (like the S3 secret's file) the session is protected by the file's permissions only: it is created readable and writable by this user alone (0600)
    /// before a byte is written, then moved into place. When the mode cannot be set, nothing is kept (the caller logs it): cookies are never left in a file others can read.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private void WriteOwnerOnly(string text)
    {
        string temp = File + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream s = new(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            using (StreamWriter w = new(s)) w.Write(text);
            if ((System.IO.File.GetUnixFileMode(temp) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                throw new UnauthorizedAccessException("The session file could not be made readable by this user only.");
            System.IO.File.Move(temp, File, overwrite: true);
            AppLog.Logger("SharePoint").LogInformation("The SharePoint session is kept in {Path}, readable by this user only (this system has no per-user encryption like Windows DPAPI)", File);
        }
        finally { try { System.IO.File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
