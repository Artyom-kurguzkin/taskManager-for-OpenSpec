namespace WorkItems.PublicDTOs;

/// <summary>One line of a change's events.log: something that happened to the work item, who did it and when (see WorkItemsApi.GetEvents for the kinds).</summary>
/// <param name="From">A merge carried the line over from that work item.</param>
/// <param name="Via">The chat prompt whose agent wrote it (<c>chat:&lt;chatId&gt;#p&lt;promptNo&gt;</c>, the envelope's optional <c>via</c>, #wi247), or null.</param>
/// <param name="Id">A JSON event's id (the envelope's <c>id</c>): what a chat's event bubble names to find it in the worklog (#wi247 C4). Null for a plain line.</param>
public sealed record WorkItemEvent(DateTime At, string By, string Kind, string Text, int? From = null, string? Via = null, string? Id = null);
