# 0025. Commits authored with the ID-based GitHub noreply address

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Commits were initially authored `salixbloom@users.noreply.github.com`, inherited from global git
config. GitHub's reference states that accounts created **after 2017-07-18** use
`ID+USERNAME@users.noreply.github.com`, and only earlier accounts use the bare username form. The
public user API reports `salixbloom` as created **2023-01-17**, id **122841232** - so the bare
address was the wrong form for this account and would likely have left every commit unattributed.

## Decision

Commits are authored **`Willow Bloom <122841232+salixbloom@users.noreply.github.com>`**, set as a
repo-local `user.email`.

## Consequences

- Commits attribute to the account - confirmed rendering correctly on GitHub.
- The personal email address appears nowhere in this repo's history.
- The ID-based form also **survives a username change**, which the username-based form does not.
- **The global config still carries the legacy address**, so other repos on this machine will keep
  authoring commits that likely do not attribute. Left alone deliberately: it affects projects
  outside this one.
- Getting here took three history rewrites, the last requiring a force-push to a published branch.
  The lesson: determine the correct noreply form from the user API *before* rewriting anything.

## Enforcement

`git log --format='%ae' | sort -u` should return exactly one address. Repo-local config covers new
commits.
