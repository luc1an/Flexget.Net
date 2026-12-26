# Submission history artwork

Activity and Dashboard submission cards now offer **Change artwork**. Choose the
entry and Movie or TV series, then **Manage TMDb artwork**. The existing metadata
dialog supports search, explicit match selection, refresh and confirmed clearing.
Multi-entry execution details show the saved poster beside each release.

Identified TV series share one owner-scoped match across existing and future
submission episodes, season packs and seasons. A changed or cleared TV match
updates those episodes together. Movies and unidentified entries keep per-entry
matches. Artwork does not change Series-page associations, submission outcomes,
learning, reservations or duplicate protection. Selecting another media type switches the entry's active
artwork association; switching back restores its previous association, including
a cleared match. No provider search happens during history reads.

Implementation:

- `NativeStateStore.Metadata.cs` adds the presentation-only
  `native_submission_artwork` association table, keyed by owner/execution/entry,
  with a reference to the existing owner-scoped metadata store. An additional
  `native_submission_series_artwork` table maps a normalized series name to the
  shared metadata key, under the same owner. The native schema allowlist accepts
  both additive tables on subsequent starts.
- An authenticated, CSRF-protected POST to
  `/api/execution/history/{id}/entries/{entryId}/artwork` registers or selects the
  movie/TV association for an existing owned receipt entry. It accepts only a
  media type, not client-supplied titles, metadata keys, artwork URLs or paths.
- Existing history list, detail and reconciliation responses project optional
  validated metadata references onto entries. Stored receipts are not rewritten.
  A history list reads the owner's bounded shared-match map once, plus one local
  association query per receipt, without contacting TMDb. Existing metadata limits
  and version-conflict checks remain.
- `SubmissionArtworkDialog.tsx` reuses `MetadataMatchDialog`. Shared card and
  detail components display saved posters; the history API parser validates
  references and the shared TMDb artwork URL allowlist. Closing an edited artwork
  dialog reloads authoritative history so previously unmatched sibling episodes
  immediately receive the poster. Already-shared keys also update together locally.
- Artwork associations are retained separately when removable history is deleted,
  as with the existing metadata store. History disappearance prevents preparing
  further associations through this endpoint; execution safety records remain.

`SubmissionSeriesArtwork.cs` groups structured manual series names, or unambiguous
episode/season-pack results from the existing bounded native classifier for old
automated receipts. Name normalization preserves punctuation and distinguishing
years, while normalizing case and whitespace. Explicit movie associations win over
TV inference. Unidentified entries are not grouped by approximate title matching.

At backend startup, existing unambiguous per-episode TV matches are adopted locally
into the shared map. Their original metadata keys and versions are reused, so no
TMDb search or re-selection is needed. Conflicting older choices remain separate
until a user explicitly chooses a shared match. Opening an unselected shared
association does not discard those older posters. Receipts and safety state are
never rewritten by this migration.

Validation includes persistence across restart, schema migration compatibility,
past/future/cross-season inheritance, season packs, adoption of an existing episode
match, conflicting choices, remake and owner separation, explicit movie overrides,
clear/type switching, receipt/state preservation,
authentication, ownership, CSRF, invalid inputs, frontend matching/clearing and
invalid-reference rejection. TMDb responses in tests are synthetic; real TMDb
credentials remain required for actual searches and selection.

Checks passed: 456 frontend tests in 34 files, 38 relevant backend integration
tests, TypeScript checks and the production build. The existing Vite main-bundle
size warning remains.

No commit, push or tag was created.
