using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TaskManager.Agents;

/// <summary>
/// Runs on every value of every chat line before it is written (#wi247 2.5): takes out what must never be kept in a chat file. <c>Bearer …</c>, <c>sk-ant-…</c>, AWS access key ids and secret keys,
/// a PEM private key block (to its end marker, or to the end of the text when it is cut off), and the board token's value (and any other literal value the host names). The redaction is by value,
/// on the whole text: a secret split across two chunks is whole again by the time a reply is written (a reply line is one message). It over-redacts rather than miss, and the line stays valid JSON because it works on values, not on the line's text.
/// </summary>
public sealed class ChatRedactor(Func<IEnumerable<string>>? secrets = null)
{
    public const string Mask = "[redacted]";
    private const int ShortestSecret = 8;   // a shorter literal would mask ordinary words

    private static readonly Regex[] Patterns =
    [
        new(@"-----BEGIN [A-Z0-9 ]*KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*KEY-----|$)", RegexOptions.Compiled),
        new(@"\bBearer\s+[A-Za-z0-9._~+/=\-]+", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"\bsk-ant-[A-Za-z0-9_\-]+", RegexOptions.Compiled),
        new(@"\b(?:AKIA|ASIA|AGPA|AIDA|AROA|ANPA|ANVA|AIPA)[A-Z0-9]{16}\b", RegexOptions.Compiled),
        new(@"\b(?:aws_)?secret_?access_?key\b[""']?\s*[:=]\s*[""']?[A-Za-z0-9/+=]{20,}", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    ];

    public string Redact(string text)
    {
        if (text.Length == 0) return text;
        foreach (Regex pattern in Patterns) text = pattern.Replace(text, Mask);
        if (secrets is not null)
            foreach (string secret in secrets())
                if (secret.Length >= ShortestSecret) text = text.Replace(secret, Mask, StringComparison.Ordinal);
        return text;
    }

    /// <summary>Redacts every string in the object and its arrays and objects, in place.</summary>
    public void RedactAll(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (string key in o.Select(p => p.Key).ToList())
                    if (o[key] is JsonValue v && v.TryGetValue(out string? s)) o[key] = Redact(s);
                    else RedactAll(o[key]);
                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                    if (a[i] is JsonValue v && v.TryGetValue(out string? s)) a[i] = Redact(s);
                    else RedactAll(a[i]);
                break;
        }
    }
}
