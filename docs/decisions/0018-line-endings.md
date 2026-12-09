# 0018. LF everywhere, snapshots exempt from normalisation

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Development is on Windows while CI runs on Linux. `.editorconfig` sets `end_of_line = lf` and
`dotnet format --verify-no-changes` enforces it for C#, so a Windows checkout rewriting to CRLF
would fail the format gate. Separately, Verify snapshots are compared byte for byte, so any
normalisation of those files breaks the comparison.

## Decision

- `.editorconfig`: `end_of_line = lf`.
- `.gitattributes`: `* text=auto eol=lf`.
- `git config core.autocrlf false` locally.
- **`*.verified.* -text`** so git never normalises a snapshot.
- `.gitignore`: `*.received.*`, since those are transient diffs from a failing comparison. The
  `*.verified.*` files **are** committed - they are the approved snapshots.

## Consequences

- One line-ending convention across both platforms; the format gate passes on each.
- Snapshots survive a checkout on any platform.
- Non-C# files (csproj, json, md) still sit as CRLF in a Windows working tree and are normalised on
  commit, which produces "CRLF will be replaced by LF" warnings on `git add`. Cosmetic.

## Enforcement

`dotnet format --verify-no-changes` in CI, and `.gitattributes` on checkout. Snapshot byte-exactness
was verified by inspecting the staged blob.
