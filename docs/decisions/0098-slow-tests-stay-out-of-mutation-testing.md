# 0098. Slow whole-city tests stay out of mutation testing

- **Status:** Accepted
- **Date:** 2026-12-27

## Context

The nightly mutation job took 26 minutes on 2026-12-19. It has since hit its 3-hour limit, without giving a score, on every
run checked from 2026-12-23. Stryker times each test once to learn which code it covers. A test too slow for that is
marked "Dubious" and run against every mutant instead. In run 52049592531 that was 11 test cases against 2,510 mutants.

Matching the IDs in that log to test names gave eight tests. Each steps a whole city through hours or a full day.

## Decision

- **`stryker-config.json` leaves those eight tests out by name.** They still run on every push and every night.
- **The 75% score needed to pass does not change.** If it fails without these tests, the answer is a quick test for the gap.
- **No separate mutation job for the slow tests.** At about 110 seconds a round it would need about 77 hours of machine time.
- **A longer time limit was rejected.** It would hide the next slow test.
- **An Architecture test checks that every name on the list exists.** Stryker ignores a name that matches nothing, so a
  renamed test would quietly bring the problem back.

## Consequences

- A mistake that only these eight tests catch now counts as missed in the mutation score.
- A new whole-city test can slow the job again. The log names it by ID after "marking as Dubious". To find the test,
  run the test program with `-preEnumerateTheories -list full/json` from the same folder path, since IDs depend on it.
