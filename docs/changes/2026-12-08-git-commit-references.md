# Link work items to local Git commits

A finished task often has a specific code change behind it. A structured commit
reference makes that evidence easy to copy and inspect without searching notes
or adding a hosted integration.

## What changed

- Each project can point to a local Git working tree. Task references resolve to
  the full commit hash and Git's exact committer timestamp, including its offset.
- The macOS task inspector and editor group Completed, Committed, and Commit ID
  above notes. A short hash keeps the row compact; clicking it copies the full
  hash. The timestamp is derived and read-only, with a visibility preference.
- Menu actions and shortcuts copy the ID, toggle its date, and view the commit.
  The built-in viewer reads local Git details. GitHub is another destination;
  GitNav requires a separate companion URL handler and is not delivered here.
- CLI/MCP use the same core validation. Existing resolved references remain
  editable offline; invalid references are rejected. Repository paths stay local.
- Migrations 11 and 12 add commit metadata and repository associations. Export
  format 10 retains references and still accepts older exports.

## Compatibility and verification

The upstream label-wrapping behavior and Windows C ABI module are retained.
Legacy C ABI updates that omit commit fields preserve their saved values under
the same store lock; an explicit null commit ID still unlinks the reference.
This protects metadata when Windows edits a task without adding a Windows UI
for the feature. Rust tests cover this boundary, invalid/immutable metadata,
offline editing, and export/import. macOS checks use temporary stores and
light/dark screenshots. Build prerequisites remain separate PRs #29, #31, #32;
they are applied only to the local verification checkout on the older SDK.

Native Windows UI behavior still needs validation on Windows.

Review: [proposal #39](https://github.com/igorsyrbu/openboard/issues/39) and
[PR #40](https://github.com/igorsyrbu/openboard/pull/40).

Change-note filenames use `YYYY-MM-DD-short-description.md`: the date records
when the note was introduced, and the slug describes the change. PR numbers
belong in the note, so a renamed or split PR does not require renaming files.
