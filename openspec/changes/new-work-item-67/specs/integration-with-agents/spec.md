## ADDED Requirements

### Requirement: Agents read a work item's attachments over MCP
The board tools SHALL list each note's and the description's attachments (path, size, type) in a detailed board_get, and board_attachment SHALL return one: an image as image content, a text file as text, anything else as an embedded file. Only files the item attaches, inside its attachments folder, SHALL be served.

#### Scenario: board_get detailed lists each note's and the description's attachments
- **WHEN** an agent reads an item with attachments in detailed format
- **THEN** each note and the description list their attachments with path, size and type

#### Scenario: An agent reads an image attachment back as image content, and a text one as text
- **WHEN** an agent calls board_attachment with an image's path, then a text file's name
- **THEN** the image comes back as image content and the text file as its text

#### Scenario: Reading a path outside the item's attachments is refused
- **WHEN** an agent asks for a path that climbs out, another item's file or a file no attachment names
- **THEN** the call is refused and nothing is read

### Requirement: Agents attach files over MCP
board_attach SHALL store a file (base64, or a path on this computer) where the app's paste stores it, on a note with its attachment-added event, or on the description with a link added, and SHALL answer the stored path. It SHALL require `agent` and refuse files over 10 MB.

#### Scenario: An agent attaches a file to a note: it is stored, the attachment-added event recorded and the note lists it
- **WHEN** an agent attaches a file to a note of the item
- **THEN** the file is stored, the note lists it and the attachment-added event carries its path, size and hash

#### Scenario: An agent attaches an image to the description, which links it
- **WHEN** an agent attaches an image without a note
- **THEN** the file is stored under the item's folder and the description links it

#### Scenario: An attachment over 10 MB is refused, and nothing is written
- **WHEN** an agent attaches a file over 10 MB
- **THEN** the call is refused with the limit and nothing is written

#### Scenario: board_attach without agent is refused
- **WHEN** board_attach is called without `agent`
- **THEN** the call is refused and nothing is written
