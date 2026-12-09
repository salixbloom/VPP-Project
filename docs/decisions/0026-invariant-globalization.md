# 0026. `InvariantGlobalization` is enabled

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Determinism is a correctness property. Culture-sensitive string comparison, casing and number
formatting vary by machine locale and by ICU version, which is a route to results that differ
between developer machines and CI.

## Decision

`InvariantGlobalization` is `true` in `Directory.Build.props`. This is an addition, not something
`PLAN.md` requires.

## Consequences

- Culture cannot leak into comparisons or formatting, so one source of cross-machine variation is
  removed.
- Smaller deployment footprint, no ICU dependency.
- **Revisit before `PLAN.md` 1.7.** That phase parses Census ACS, NREL ResStock, NOAA and NSRDB
  files. Invariant mode changes culture-sensitive parsing behaviour, and any of those parsers
  relying on a specific culture would need explicit `CultureInfo.InvariantCulture` handling rather
  than ambient culture.
- Any future user-facing formatting must be explicit about culture rather than relying on ambient
  settings.

## Enforcement

None automatic. Flagged here and in `.agent/CONTINUITY.md` as a thing to re-examine at 1.7.
