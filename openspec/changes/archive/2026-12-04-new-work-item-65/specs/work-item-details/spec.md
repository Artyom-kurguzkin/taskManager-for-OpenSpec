## MODIFIED Requirements

### Requirement: The description editor previews its images
A picture pasted into a work item's description (a markdown image with a repository-relative path) SHALL show as the image in the description, never as markdown text. While the description is edited, the editor SHALL show a preview of each image the text embeds above the text box, so the box filling the window does not hide it.

#### Scenario: Editing a description with an image
- **WHEN** the user edits a description that embeds a pasted image
- **THEN** the image's preview is shown above the text box

#### Scenario: Pasting an image while editing
- **WHEN** the user pastes an image into the description editor
- **THEN** its preview appears at once

#### Scenario: A picture pasted into the description shows as the image in the description, and above the text box while it is edited
- **WHEN** the description embeds a pasted picture and the user reads it, then double-clicks it to edit
- **THEN** the description shows the image, and the editor shows its preview above the text box

## ADDED Requirements

### Requirement: New work items are dated today
A new work item, made in the app or by an agent, SHALL start and be due today, the creating computer's local day. Items that already exist SHALL keep their dates.

#### Scenario: A new work item starts and is due today, made by the app or by an agent; an existing item keeps its dates
- **WHEN** the user presses New work item and an agent creates an item from a brief, while an older item has no dates
- **THEN** both new items have start and due today, and the older item still has none
