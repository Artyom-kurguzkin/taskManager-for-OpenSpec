using System.Security.Cryptography;

namespace TaskManager.Agents;

/// <summary>
/// A file the owner attaches to a prompt (#wi247 C7, plan 2.6): from the file picker (<paramref name="Path"/>, read when the prompt is sent) or pasted (<paramref name="Bytes"/>).
/// The chat file keeps it by reference only (<see cref="Reference"/>: name, type, size, sha256), never its bytes.
/// </summary>
public sealed record PromptAttachment(string Name, string MimeType, long Size, string Sha256, string? Path = null, byte[]? Bytes = null)
{
    /// <summary>The most a file sent whole (an image, an embedded file) may weigh.</summary>
    public const long SentLimit = 10L * 1024 * 1024;

    /// <summary>The image types an agent takes as an image block.</summary>
    public bool IsImage => MimeType is "image/png" or "image/jpeg" or "image/gif" or "image/webp";

    public ChatAttachment Reference => new(Name, MimeType, Size, Sha256);

    /// <summary>A file chosen from disk: its hash is taken now, its bytes are read only when it is sent whole.</summary>
    public static PromptAttachment FromFile(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        using FileStream file = File.OpenRead(full);
        string sha = Convert.ToHexStringLower(SHA256.HashData(file));
        return new(System.IO.Path.GetFileName(full), MimeOf(full), file.Length, sha, full);
    }

    /// <summary>A pasted file (a clipboard image).</summary>
    public static PromptAttachment FromBytes(string name, byte[] bytes) => new(name, MimeOf(name), bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), null, bytes);

    internal byte[] Read() => Bytes ?? File.ReadAllBytes(Path!);

    public static string MimeOf(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".md" => "text/markdown",
        ".txt" or ".log" or ".cs" or ".razor" or ".js" or ".ts" or ".css" or ".ps1" or ".py" or ".yaml" or ".yml" or ".xml" or ".csv" => "text/plain",
        ".json" => "application/json",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };
}
