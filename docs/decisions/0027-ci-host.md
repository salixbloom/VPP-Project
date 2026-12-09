# 0027. GitHub is the CI host; GitLab is abandoned in place

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.2 specifies "GitHub Actions". The first remote configured was GitLab
(`git@gitlab.com:salixbloom/vpp-project.git`), where `.github/workflows/*` are simply inert - GitLab
runs `.gitlab-ci.yml`. The three workflows were pushed there and never ran. GitLab's free tier also
provides 400 compute minutes per month, against GitHub Free's "$12 USD worth of compute usage per
month" - roughly 2,000 standard-Linux minutes - and public repositories on GitHub are free and
unlimited.

## Decision

**GitHub is the CI host.** `origin` is `git@github.com-salixbloom:salixbloom/VPP-Project.git`, and
`PLAN.md` 0.2's "GitHub Actions" wording therefore needs no amendment.

The GitLab remote is **kept but frozen**: `gitlab/main` sits at `5037b41` with superseded history,
and will not be pushed again. The owner accepts that, the project being private.

## Consequences

- The existing workflows are live and verified rather than inert.
- The compute budget is a non-issue at ~2,000 min/month for a daily nightly plus pushes and PRs, and
  would vanish entirely if the repo were public.
- `gitlab/main` retains an older authorship (a personal email, before
  [0025](0025-commit-authorship.md)) and diverges from `origin`. It is stale by decision, not
  oversight.
- **The remote URL must use the `github.com-salixbloom` SSH alias.** `~/.ssh/config` binds that host
  to `id_ed25519_salixbloom` with `IdentitiesOnly`; the *default* key on this machine authenticates
  as a different GitHub account (`Sinuboh`), so a plain `git@github.com:...` URL fails.

## Enforcement

`git remote -v`, and CI runs observed green on GitHub.
