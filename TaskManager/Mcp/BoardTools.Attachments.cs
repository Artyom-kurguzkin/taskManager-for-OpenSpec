using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Notes;
using Notes.PublicDTOs;
using WorkItems;

namespace TaskManager.Mcp;

/// <summary>#wi260: the feed's attachments over MCP. board_attachment returns one (an image as image content a model sees), board_attach stores one the way the app's paste does.</summary>
public sealed partial class BoardTools
{
    /// <summary>The largest file either tool moves: an attachment is a screenshot or a log, and base64 makes it a third larger in the message.</summary>
    internal const int AttachmentLimit = 10 * 1024 * 1024;

    /// <summary>The image types a model takes as image content; any other image goes as a file.</summary>
    private static readonly Dictionary<string, string> Images = new(StringComparer.OrdinalIgnoreCase) { [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp" };

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".bmp"] = "image/bmp", [".svg"] = "image/svg+xml", [".pdf"] = "application/pdf", [".zip"] = "application/zip", [".json"] = "application/json", [".xml"] = "application/xml",
        [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv", [".html"] = "text/html", [".htm"] = "text/html", [".trx"] = "application/xml",
    };

    /// <summary>The media type of a file by its name; a link is "link".</summary>
    internal static string TypeOf(string entry) =>
        Uri.TryCreate(entry, UriKind.Absolute, out Uri? u) && u.Scheme is "http" or "https" ? "link"
        : Images.TryGetValue(Path.GetExtension(entry), out string? image) ? image
        : Types.GetValueOrDefault(Path.GetExtension(entry), "application/octet-stream");

    /// <summary>The item's attachments as board_get (detailed) lists them: path, size (null for a link or a file not on this computer) and type.</summary>
    private static AttachmentRow AttachmentOf(string root, string entry)
    {
        string type = TypeOf(entry);
        FileInfo file = new(Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar)));
        return new AttachmentRow(entry, type != "link" && !entry.Contains("..") && file.Exists ? file.Length : null, type);
    }

    [McpServerTool(Name = "board_attachment", ReadOnly = true, UseStructuredContent = false)]
    [Description("Read one attachment of a work item (a note's or the description's, as board_get detailed lists them): an image comes back as image content, a text file as text, anything else as an embedded file.")]
    public Task<CallToolResult> BoardAttachment(
        [Description("The work item number.")] int id,
        [Description("The attachment's path as board_get (detailed) lists it, or its file name when only one attachment of the item has it.")] string path,
        [Description(RepoHelp)] string? repo = null) =>
        Run(repo, root =>
        {
            Item(id);
            AttachmentFile found = NotesApi.ResolveAttachment(root, id, path);
            if (!found.Ok) throw new McpException(found.Message);
            long size = new FileInfo(found.File).Length;
            if (size > AttachmentLimit) throw new McpException($"{found.Path} is {Megabytes(size)}; the tools move files up to 10 MB. Open it on this computer: {found.File}");
            byte[] bytes = File.ReadAllBytes(found.File);
            string type = TypeOf(found.Path);
            ContentBlock content = Images.ContainsKey(Path.GetExtension(found.Path)) ? ImageContentBlock.FromBytes(bytes, type)
                : Text(bytes) is string text ? new TextContentBlock { Text = text }
                : new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, new Uri(found.File).AbsoluteUri, type) };
            return new CallToolResult { Content = [new TextContentBlock { Text = $"{found.Path} ({bytes.Length:N0} bytes, {type})" }, content] };
        });

    /// <summary>The bytes as text when they are UTF-8 without NUL characters, else null.</summary>
    private static string? Text(byte[] bytes)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0) return null;
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return null; }
    }

    private static string Megabytes(long bytes) => $"{bytes / 1024.0 / 1024.0:0.0} MB";

    [McpServerTool(Name = "board_attach", Destructive = false, UseStructuredContent = true)]
    [Description("Attach a file to a note of the work item (or, without `note`, to its description), the way the app's paste does; answers the stored path. Up to 10 MB.")]
    public Task<AttachResult> BoardAttach(
        [Description("The work item number.")] int id,
        [Description("The file's name, like screenshot.png (default: the name of `path`).")] string? fileName = null,
        [Description("The file's bytes, base64.")] string? content = null,
        [Description("Instead of `content`: a file on this computer the app can read (only when you run on the same computer).")] string? path = null,
        [Description("The note (#nN) to attach it to; leave out for the item's description, which gets a link to it.")] int? note = null,
        [Description(AgentHelp)] string? agent = null,
        [Description(RepoHelp)] string? repo = null) =>
        Run(repo, root =>
        {
            string who = AgentName(agent);
            ActAs(who);
            Item(id);
            if ((content is null) == (path is null)) throw new McpException("Pass the file as `content` (its bytes, base64) or as `path` (a file on this computer), one of them. Nothing was written.");
            string name = Path.GetFileName((fileName ?? (path is null ? "" : Path.GetFileName(path.Trim()))).Trim());
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
                throw new McpException($"`fileName` must be a file name like screenshot.png{(name.Length > 0 ? $", not \"{name}\"" : "")}. Nothing was written.");
            string TooBig(long size) => $"The file is {Megabytes(size)}; an attachment is at most 10 MB. Attach a smaller file (a cropped screenshot, the end of a log). Nothing was written.";
            byte[] bytes;
            if (content is not null)
            {
                if ((long)content.Length * 3 / 4 > AttachmentLimit + 2) throw new McpException(TooBig((long)content.Length * 3 / 4));
                try { bytes = Convert.FromBase64String(content.Trim()); }
                catch (FormatException) { throw new McpException("`content` is not base64: send the file's bytes base64-encoded. Nothing was written."); }
            }
            else
            {
                FileInfo source = new(path!.Trim());
                if (!source.Exists) throw new McpException($"There is no file {source.FullName} on this computer: pass the bytes as `content` (base64) instead. Nothing was written.");
                if (source.Length > AttachmentLimit) throw new McpException(TooBig(source.Length));
                bytes = File.ReadAllBytes(source.FullName);
            }
            if (bytes.Length > AttachmentLimit) throw new McpException(TooBig(bytes.Length));

            string stored;
            if (note is int n)
            {
                if (NotesApi.Get(n) is not { } target || target.WorkItemId != id) throw new McpException($"There is no note #n{n} on #wi{id}: see board_get for its notes, or leave `note` out to attach to the description. Nothing was written.");
                (bool ok, string message) = NotesApi.AttachBytes(n, name, bytes);
                if (!ok) throw new McpException($"The file could not be attached: {message}");
                stored = NotesApi.Get(n)!.Attachments[^1];
            }
            else
            {
                (bool ok, string written) = NotesApi.AttachItemImage(root, id, name, bytes);
                if (!ok) throw new McpException($"The file could not be stored: {written}");
                stored = written;
                string target = stored.Contains(' ') ? $"<{stored}>" : stored;
                string link = Images.ContainsKey(Path.GetExtension(name)) ? $"![]({target})" : $"[{name}]({target})";
                (bool set, string why) = WorkItemsApi.SetDescription(id, WorkItemsApi.GetDescription(id).TrimEnd() + "\n\n" + link + "\n");
                if (!set) throw new McpException($"The file was stored as {stored}, but the description could not be written: {why}");
            }
            return new AttachResult(id, note, stored, bytes.Length, TypeOf(stored), RevisionOf(Item(id)));
        });
}
