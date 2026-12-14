using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace TaskManager.Agents;

/// <summary>
/// #wi280 B: the numbers of a project's chats (<c>c1</c>, <c>c2</c>, ...). One counter file, <c>numbers.txt</c>, in the chats folder: one line <c>&lt;no&gt; &lt;chat id&gt;</c> per chat, only ever appended to,
/// under a file lock (<c>numbers.lock</c>, held with FileShare.None the way the board's id counters are) so two windows starting chats at once never get the same number. The next number is one more than the
/// highest in the file. A chat file is append-only and a chat written before numbers existed has none in its head, so the file also holds the numbers given to such chats: the first time the folder is looked at,
/// the chats the file does not know are numbered oldest first. A chat file written with a <c>no</c> of its own (another computer's, a later version's) keeps it.
/// </summary>
internal static class ChatNumbers
{
    private const string FileName = "numbers.txt", LockName = "numbers.lock";

    /// <summary>The number of one chat: its line in the counter file, the chats not in it being numbered first. 0 when the folder cannot be read or written.</summary>
    public static int Of(string folder, string id) => All(folder).GetValueOrDefault(id);

    /// <summary>The numbers of every chat of the folder (chat id to number); chats not yet numbered get theirs, oldest first.</summary>
    public static Dictionary<string, int> All(string folder)
    {
        try
        {
            Dictionary<string, int> numbers = Read(folder);
            if (!Directory.Exists(folder)) return numbers;
            if (Directory.EnumerateFiles(folder, "*.jsonl").All(f => numbers.ContainsKey(Path.GetFileNameWithoutExtension(f)) || new FileInfo(f).Length == 0)) return numbers;
            using (Lock(folder))
            {
                numbers = Read(folder);
                NumberTheRest(folder, numbers, except: null);
            }
            return numbers;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { ChatStore.Log.LogWarning(e, "The chat numbers in {Folder} could not be read or written", folder); return []; }
    }

    /// <summary>Hands out the next number to the chat <paramref name="id"/> (under the lock, so two windows never share one) and records it; 0 when the folder cannot be used.</summary>
    public static int Allocate(string folder, string id)
    {
        try
        {
            using (Lock(folder))
            {
                Dictionary<string, int> numbers = Read(folder);
                NumberTheRest(folder, numbers, except: id);   // the chats of before are numbered first: a new chat comes after them
                int no = numbers.Values.DefaultIfEmpty(0).Max() + 1;
                File.AppendAllText(Path.Combine(folder, FileName), no.ToString(CultureInfo.InvariantCulture) + " " + id + "\n");
                return no;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { ChatStore.Log.LogWarning(e, "A chat number could not be allocated in {Folder}", folder); return 0; }
    }

    /// <summary>Under the lock: gives every chat file the counter does not know its number (the one in its head, else the next), oldest first, and appends them to the counter file. <paramref name="except"/>: a chat being started, whose file exists but whose number is being handed out.</summary>
    private static void NumberTheRest(string folder, Dictionary<string, int> numbers, string? except)
    {
        List<(string Id, DateTime Created, int? No)> missing = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl"))
            if (Path.GetFileNameWithoutExtension(file) is { } id && id != except && !numbers.ContainsKey(id) && new FileInfo(file).Length > 0) missing.Add(Peek(file, id));   // an empty file is a chat being started: its number is on its way
        int next = numbers.Values.DefaultIfEmpty(0).Max();
        StringBuilder add = new();
        foreach (var chat in missing.OrderBy(m => m.Created).ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            int no = chat.No ?? ++next;
            next = Math.Max(next, no);
            numbers[chat.Id] = no;
            add.Append(no.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(chat.Id).Append('\n');
        }
        if (add.Length > 0) File.AppendAllText(Path.Combine(folder, FileName), add.ToString());
    }

    private static Dictionary<string, int> Read(string folder)
    {
        Dictionary<string, int> numbers = new(StringComparer.Ordinal);
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return numbers;
        using StreamReader reader = new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
            if (line.IndexOf(' ') is > 0 and var space && int.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out int no) && line[(space + 1)..].Trim() is { Length: > 0 } id)
                numbers[id] = no;
        return numbers;
    }

    /// <summary>A chat file's first <c>chat</c> line: its time and the number it carries, if any (the head of a chat of before has none).</summary>
    private static (string Id, DateTime Created, int? No) Peek(string file, string id)
    {
        DateTime created = DateTime.MinValue;
        int? no = null;
        try
        {
            using StreamReader reader = new(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
            if (reader.ReadLine() is { } line && JsonNode.Parse(line) is JsonObject head)
            {
                if (DateTime.TryParse((string?)head["created"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime c)) created = c;
                if (head["no"] is JsonValue v && v.TryGetValue(out int n) && n > 0) no = n;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        if (created == DateTime.MinValue && id.Length >= 15 && DateTime.TryParseExact(id[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t)) created = t;
        return (id, created, no);
    }

    /// <summary>The counter's lock: a file held open with FileShare.None, polled with a growing delay (as <c>IdAllocator.Lock</c> does); it dies with its process.</summary>
    private static FileStream Lock(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, LockName);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        for (int delay = 25; ; delay = Math.Min(delay * 2, 400))
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= until) throw new TimeoutException($"Could not take the chat number lock ({path}) within 5 seconds", e);
                Thread.Sleep(delay);
            }
        }
    }
}
