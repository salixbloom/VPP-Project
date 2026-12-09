# 0023. `feature/**` to `develop` (squash) to `main`

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Phase 0.1 and 0.2 were committed directly to `main`, which does not scale past one person and leaves
no review point.

## Decision

- **`main`** is stable; **`develop`** is integration. No direct commits to either.
- Work happens on **`feature/<slug>`** branches cut from `develop`.
- Feature branches **squash-merge** into `develop` - one commit per feature, with the full rationale
  in the squash message.
- `develop` merges into `main` for releases.
- `develop` is the GitHub **default branch**, and **squash merge is the only enabled merge method**,
  so the policy is enforced by the repo rather than remembered.

## Consequences

- `develop`'s history is one readable commit per feature; intermediate commits are not preserved.
- Scheduled workflows run only on the default branch, so the nightly suite tests integrated work -
  which is what a develop-centric flow wants.
- **CI triggers must track this.** They originally covered only `main`, which would have left
  feature pushes and PRs into `develop` running no CI at all. See [0024](0024-ci-tiering.md).
- Direct squash-merge into `develop`, bypassing a PR, is reserved for a genuine bootstrap - such as
  landing a `pull_request` trigger change that cannot take effect until the base branch carries it -
  and must be declared at the time.

## Enforcement

Repo settings (default branch, squash-only). Branch protection is **not** enabled - see the caveat
in [0024](0024-ci-tiering.md) about required status checks.
