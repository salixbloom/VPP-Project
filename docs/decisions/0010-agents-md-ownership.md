# 0010. A VPP-specific `AGENTS.md` replaces the inherited one

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`AGENTS.md` arrived in this repo byte-identical to `C:\Code\ffs-planner\AGENTS.md` (confirmed with
`diff -q`). It carried that project's repo-specific sections - native MetaHuman generation via
`D:\UE_5.8`, and COLMAP dense reconstruction via `tools/metahuman/Dockerfile.*`. Neither applies
here: `D:\UE_5.8` does not exist on this machine and this repo has no `tools/` directory, while
ffs-planner has both. Its header also claimed to be `~/.codex/AGENTS.md`, which does not exist.

## Decision

`AGENTS.md` is owned by this project. The generic working agreements were kept (sourcing, read-only
default, smallest-safe-change editing, secrets, continuity file, definition of done, the
`REQUIRED USER ACTIONS` contract); the ffs-planner-specific sections were removed; VPP-specific
sections were added for the toolchain policy, hard invariants and testing obligations.

## Consequences

- Rules in `AGENTS.md` now describe this repo, so an agent following them is not chasing paths that
  do not exist.
- The two files have diverged, so a future improvement to the shared agreements must be copied
  deliberately rather than inherited.
- `PLAN.md` stays the authority on *what* to build; `AGENTS.md` on *how to work*.

## Enforcement

Review. The original remains intact at `C:\Code\ffs-planner\AGENTS.md`, so nothing was lost.
