using TaskManager.Agents;

namespace TaskManager.Tests.Fakes;

/// <summary>Driving a chat turn that asks a permission (#wi247 C4): waiting for the permission to show, and a whole turn answered as the owner would.</summary>
public static class ChatTurns
{
    /// <summary>The permission the chat's last turn shows waiting, once it does.</summary>
    public static async Task<PermissionPart> WaitingPermissionAsync(ChatSession chat, TimeSpan wait)
    {
        DateTime until = DateTime.UtcNow + wait;
        while (true)
        {
            if (chat.Turns.Count > 0 && chat.Turns[^1].Parts.OfType<PermissionPart>().FirstOrDefault(p => p.Waiting) is { } ask) return ask;
            if (DateTime.UtcNow > until) throw new TimeoutException("No permission request showed in the turn.");
            await Task.Delay(20);
        }
    }

    /// <summary>Sends <paramref name="prompt"/>, answers the permission it asks with <paramref name="option"/> and waits for the turn to end; the turn.</summary>
    public static async Task<ChatSession.Turn> AnsweredAsync(ChatSession chat, string prompt, string cwd, TimeSpan wait, string option = "allow", IReadOnlyList<PromptAttachment>? attachments = null)
    {
        Task send = chat.SendAsync(prompt, cwd, attachments);
        PermissionPart ask = await WaitingPermissionAsync(chat, wait);
        await chat.AnswerAsync(ask, option).WaitAsync(wait);
        await send.WaitAsync(wait);
        return chat.Turns[^1];
    }
}
