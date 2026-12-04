namespace Notes.PublicDTOs;

/// <summary>An attachment a work item names, found on this computer (<see cref="NotesApi.ResolveAttachment"/>): Path is repository-relative (forward slashes), File absolute. Ok false: Message says why.</summary>
public sealed record AttachmentFile(bool Ok, string Message, string Path, string File);
