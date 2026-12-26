# YAML configuration editor

Open **Configuration Editor** in the System navigation, or **Open Configuration
Editor** in Settings. Source Files remains available for replacing a YAML/SQLite
pair. The editor follows the pinned Python FlexGet 3.22.6 edit/save workflow;
there is no variables mode because the native backend does not implement it.

The page loads the active YAML through `GET /api/management/configuration`.
CodeMirror 6 provides YAML highlighting, line numbers, indentation, folding,
undo/redo and find/replace. It follows the application's light/dark theme, scrolls
within the editor, and can be resized vertically. Ctrl/Cmd+F opens search;
Ctrl/Cmd+Z undoes edits and Ctrl/Cmd+S saves. Tab retains its accessible focus
behavior; use the editor's standard Ctrl/Cmd+] and Ctrl/Cmd+[ indentation commands.
The editor is loaded in a separate JavaScript chunk when visiting its route.

**Validate** posts the current raw UTF-8 text to the existing validation endpoint.
Errors and compatibility warnings use the M8.1 response contracts. Syntax issues
with locations mark the relevant editor line and offer a Go to line action.
Validation is structural and partial; it does not guarantee task execution or
upstream plugin compatibility. CodeMirror is not an independent authoritative
YAML validator.

**Save Configuration** sends the same raw text with PUT and the existing
same-origin cookies and header CSRF token. Success is shown only after the
backend confirms activation. Actions and editing are disabled while requests are
pending, and a synchronous guard prevents duplicate saves. Rejected requests keep
the current text and unsaved state. A malformed/unreadable response is treated as
an unconfirmed result; reload to check the active state if a save response was lost.
`saveEnabled=false` keeps reading, editing and validation available but explains
why saving is disabled. Authentication/authorization failures disable editing and
submissions until the user signs in again and reloads.

The loaded/saved text is the local baseline for the unsaved-changes indicator.
Reload prompts before discarding edits and replaces the editor only after a
successful fetch. A React Router blocker prompts before in-app navigation,
including Back/Forward; a beforeunload handler requests the browser's standard
confirmation for refreshing or closing a dirty tab. Browsers control whether
that confirmation appears and its wording. Leaving during a pending save warns
that activation may already have occurred. Reload does not restart the API or
scheduler. Concurrent browser edits retain the backend's last-writer-wins behavior.
Sign out uses the same dirty/pending-save condition and discard dialog before
the authentication request starts. Cancelling leaves the session and editor
intact; clean editors and other pages retain immediate sign out.

Raw YAML remains in component/editor memory only, including native undo history.
Undo effects retain raw edit ranges and replaced text, not full source snapshots.
Grouped undo/redo applies those inverse edits in order, preserving mixed line
endings without a second history in React. Theme and diagnostic updates preserve
the existing CodeMirror history.
It is never written to browser storage, URLs, console logs, telemetry or
notifications, and is never rendered as HTML. Raw text handling preserves BOMs,
comments and existing CRLF/LF/CR line endings rather than serializing a parsed
document. Newly inserted line breaks use the document's first line-ending style
(LF for a document without line breaks). Undo/redo restores original separators.
Unmounting releases the editor and aborts outstanding fetches. Failed API requests
use fixed safe messages; structured validation diagnostics are projected by code
rather than displaying arbitrary proxy/server bodies.

The backend's 1 MiB UTF-8 limit remains authoritative. No backend, database,
scheduler, telemetry, autosave, revision/history or variable-engine changes are
included.

Verification uses the existing TypeScript, Vitest/Testing Library, Prettier and
Vite build tooling. There is no separate ESLint/lint configuration in this repo.
Focused tests cover API contracts and raw submissions, page behavior and
navigation protection, plus the actual CodeMirror editor, line endings,
undo/redo, diagnostics and large documents. Browser smoke checks use synthetic
API responses, never a user's configuration or credentials.
