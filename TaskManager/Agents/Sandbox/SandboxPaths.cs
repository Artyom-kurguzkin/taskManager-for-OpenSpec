using System.Text.Json.Nodes;

namespace TaskManager.Agents.Sandbox;

/// <summary>
/// Windows paths and their sandbox form (#wi247 C2): sbx mounts C:\a\b at /c/a/b (agent-sandbox's InPath). The agent is given inside paths;
/// every path it sends back is turned into the host's, so tool bubbles show and open host files.
/// </summary>
public static class SandboxPaths
{
    /// <summary>C:\a\b → /c/a/b.</summary>
    public static string Inside(string host)
    {
        string full = Path.GetFullPath(host).TrimEnd('\\');
        if (full.Length < 2 || full[1] != ':') throw new ArgumentException($"Not a path on a drive: {host}");
        return "/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
    }

    /// <summary>/c/a/b → C:\a\b; a path that is not under a drive letter (/home/agent) is returned as it is.</summary>
    public static string Host(string inside) =>
        inside.Length >= 2 && inside[0] == '/' && char.IsAsciiLetter(inside[1]) && (inside.Length == 2 || inside[2] == '/')
            ? char.ToUpperInvariant(inside[1]) + ":" + (inside.Length == 2 ? @"\" : inside[2..].Replace('/', '\\'))
            : inside;

    /// <summary>Every "path" value in the agent's message (tool call locations, diffs) becomes the host path, in place; text is left alone.</summary>
    public static void ToHost(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (string key in o.Select(p => p.Key).ToList())
                    if (key == "path" && o[key] is JsonValue v && v.TryGetValue(out string? p)) o[key] = Host(p);
                    else ToHost(o[key]);
                break;
            case JsonArray a:
                foreach (JsonNode? item in a) ToHost(item);
                break;
        }
    }
}
