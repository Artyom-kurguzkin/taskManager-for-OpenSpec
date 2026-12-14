using TaskManager.Agents;

namespace TaskManager.Tests.Fakes;

/// <summary>Driving a chat turn that asks a permission (#wi247 C4): waiting for the permission to show, and a whole turn answered as the owner would. Nothing here waits on time: each step waits for the chat to say it changed.</summary>
public static class ChatTurns
{
    /// <summary>Completes when <paramref name="condition"/> holds: checked now and at every <see cref="ChatSession.Changed"/> the chat raises (every change of what it shows does), never on a timer.</summary>
    public static async Task Until(ChatSession chat, Func<bool> condition)
    {
        TaskCompletionSource met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() { if (condition()) met.TrySetResult(); }
        chat.Changed += Check;
        try
        {
            Check();
            await met.Task;
        }
        finally { chat.Changed -= Check; }
    }

    /// <summary>The permission the chat's last turn shows waiting, once it does.</summary>
    public static async Task<PermissionPart> WaitingPermissionAsync(ChatSession chat)
    {
        PermissionPart? Ask() => chat.Turns.Count > 0 ? chat.Turns[^1].Parts.OfType<PermissionPart>().FirstOrDefault(p => p.Waiting) : null;
        await Until(chat, () => Ask() is not null);
        return Ask()!;
    }

    /// <summary>Sends <paramref name="prompt"/>, answers the permission it asks with <paramref name="option"/> and waits for the turn to end; the turn.</summary>
    public static async Task<ChatSession.Turn> AnsweredAsync(ChatSession chat, string prompt, string cwd, string option = "allow", IReadOnlyList<PromptAttachment>? attachments = null)
    {
        Task send = chat.SendAsync(prompt, cwd, attachments);
        PermissionPart ask = await WaitingPermissionAsync(chat);
        await chat.AnswerAsync(ask, option);
        await send;
        return chat.Turns[^1];
    }
}
