# Spokane VPP — Agent Working Agreements

Working agreements for agents in `C:\Code\VPP`.

`PLAN.md` is the authority on **what** to build and on the testing strategy. This file is the
authority on **how to work**: toolchain, safety, verification, and the invariants that are easy to
violate. Where they overlap, `PLAN.md` wins on content; this file wins on process. Do not duplicate
`PLAN.md` here — point at it.

**Project:** a C#/.NET simulation of a Spokane-scale city (~100,000 homes, scaling to 1,000,000)
with behind-the-meter devices, plus a VPP server pooling them under BAAJA Section 2108-style rules.

---

## Toolchain policy (REQUIRED)

This project is split deliberately: **.NET runs on the host, everything else runs in a container.**

### Host-native: the .NET toolchain

Build, test, benchmark and run with the host `dotnet` SDK. Reproducibility comes from .NET's own
pinning mechanisms, which must all be in place:

- `global.json` pinning the exact SDK version with `"rollForward": "disable"`.
- `Directory.Packages.props` for central package management (`PLAN.md` 0.1) plus committed
  `packages.lock.json`; restore with `--locked-mode` in CI.
- Deterministic builds enabled in `Directory.Build.props` (`PLAN.md` 0.1).

Rationale — these achieve what a build container is *for* (pinned toolchain, CI matches local,
nothing installed implicitly), so a build container would re-derive a guarantee already in hand,
at a documented cost. Upstream maintains a supported containerized path (`microsoft/aspire-devcontainer`)
and is explicit about its price: Docker-in-Docker "gives Aspire an isolated Docker daemon inside the
Dev Container, which avoids depending on host-specific socket mounting but requires additional CPU,
memory, storage, and privileges"; it "adds startup and I/O overhead"; "Dev Containers run with
elevated privileges when using Docker-in-Docker"; nested container networking depends on the DinD
configuration; and "the maintained template requests 8 CPUs, 32 GB of memory, and 64 GB of storage".
Paying that to re-derive what `global.json` already gives is a bad trade for this project. This is a
cost judgement, not a claim that the containerized path does not work — it does, and it is supported.
Revisit if the DinD cost drops or if host-SDK drift ever actually bites.
Sources: <https://aspire.dev/get-started/dev-containers/>,
<https://github.com/microsoft/aspire-devcontainer>.

### Containerized: everything else

- **Aspire-orchestrated infrastructure** — Mosquitto, TimescaleDB (`PLAN.md` 0.6). Aspire owns
  their lifecycle; do not install brokers or databases on the host.
- **Testcontainers fixtures** for `Integration` tests (`PLAN.md` 0.7, 1.11).
- **`buf`** for `.proto` breaking-change checks (`PLAN.md` 0.2, 0.4) — run from an image.
- **The Phase 1.7 data pipeline** (Census ACS, NREL ResStock, NOAA, NSRDB) — pinned Python image,
  committed under `data/`. Raw data stays git-ignored; outputs must be reproducible.
- **Phase 1.9 power flow** (OpenDSS or a pandapower sidecar) — pinned image.

**Never install non-.NET system packages on the host.** No `apt`, `pip`, `choco`, `winget` or
`npm -g` for project tooling. If a tool is needed, containerize it and pin the image by digest or
exact tag. Ask before any exception.

### The Docker boundary (REQUIRED)

Docker Desktop's Linux engine must be running for `Integration`, `EndToEnd` and data-pipeline work.
As of 2026-12-09T01:54Z it was **not** running on this machine
(`open //./pipe/dockerDesktopLinuxEngine: The system cannot find the file specified`), while host
`dotnet` 11.0.100 worked.

Therefore: **`Unit`, `Property`, `Analytical`, `Golden`, `Determinism`, `Equivalence`,
`Metamorphic`, `Statistical`, `Contract` and `Architecture` tests must never require Docker.**
Keep that boundary intact — it is what lets the core model suites run when the engine is down, and
it matches the CI tiering in `PLAN.md` 0.2. If a core-category test starts needing a container,
that is a design smell: fix the test, do not relax the rule.

When Testcontainers runs inside a container (CI), use the documented sibling-container pattern:
mount `/var/run/docker.sock.raw`, and on Docker Desktop set
`TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal`.
Source: <https://dotnet.testcontainers.org/dind/>.

`UNCONFIRMED` — whether current Aspire tooling targets the host's .NET 11.0.100; available material
referenced .NET 10. Verify against upstream before pinning `global.json`; do not guess.

---

## Hard invariants

These come from `PLAN.md` 0.3 and are listed here because violating one silently corrupts results.
Changing any of them requires a decision record in `docs/decisions/`.

- **Sign:** positive kW = drawing from the grid; negative = exporting.
- **Units:** kW, kWh, °C. No other units anywhere inside the system.
- **Time:** sim time is `long` seconds since a fixed epoch, carried in every message. Never
  wall-clock time in sim logic.
- **Numbers:** `float` for state; `double` for long-running accumulators (energy totals, ledgers).
- **Hierarchy:** device → home (meter) → transformer → circuit (= sim region) → substation.
- **IDs:** `uint` in messages; a registry maps IDs to metadata.
- **Determinism:** same scenario + same seed = bit-identical results, at any thread count, on
  either engine. This is a correctness property, not a nicety.
- **Engine order:** the reference engine must pass its full suite before event-driven engine work
  starts (`PLAN.md` 1.14). The fast engine is proven against the reference engine, never the
  reverse.

## Branching and merge policy (REQUIRED)

- **`main`** is the stable branch. **`develop`** is the integration branch. **Never commit
  directly to either.**
- All work happens on a **feature branch** cut from `develop`, named `feature/<short-slug>`.
- Feature branches merge into `develop` **squashed** - one commit per feature on `develop`. The
  squash commit message carries the full rationale; the branch's intermediate commits are not
  preserved.
- `develop` merges into `main` for releases.
- CI covers this flow: `.github/workflows/ci.yml` and `proto.yml` trigger on pushes to `main`,
  `develop` and `feature/**`, and on pull requests targeting `main` or `develop`. If a new
  long-lived branch pattern is introduced, update those triggers or it will run no CI.
- `buf breaking` baselines against **`develop`**, not `main`, since that is what feature work
  merges into.
- **`develop` is the repository default branch**, and **squash merge is the only merge method
  enabled** - so the policy above is enforced by the repo, not just by convention.
- Scheduled workflows (`nightly.yml`) run only on the default branch - a GitHub constraint, not a
  choice. Since `develop` is default, the nightly suite tests integrated work, which is what a
  develop-centric flow wants.
- The `docker-tests` and `benchmark-smoke` jobs run on pull requests **and** on pushes to
  `develop`/`main`. The **`pull_request` path is verified** (it is what made these two jobs run for
  the first time). The **`develop`/`main` push path is NOT yet confirmed**: a push run reported as
  "all green" does not distinguish three jobs passing from one passing and two skipping, and only
  the latter would mean the `github.ref` conditions are wrong. Treat the push gating as an intended
  safety net that still needs confirming - check a develop push run shows three jobs, none
  skipped. Note a same-repo PR fires **both** events, so you will see
  two runs - 4 passed / 2 skipped is the expected shape, not a fault.

## Testing obligations

`PLAN.md` holds the full strategy. Non-negotiable in review:

- Every PR includes tests for what it changes. Every bug fix starts with a failing test.
- Every physical model ships **three** kinds of test: analytical (known closed-form answer),
  property (invariants), and conservation (energy/mass balance).
- Every test carries `[Trait("Category", "...")]` so CI can tier it.
- No `Thread.Sleep` and no wall-clock time in tests — use `FakeTimeProvider` or sim time.
- No randomness without a fixed seed; property tests log their seed on failure.
- Golden files are never updated silently: explicit command plus a PR note explaining why outputs
  changed.
- Step kernels show zero allocations per step under BenchmarkDotNet.

---

## Accuracy, recency and sourcing (REQUIRED)

When a request depends on recency ("latest", "current", "as of now"):

- Establish the current date/time and state it explicitly in ISO format (`date -Is`).
- Prefer official/primary sources: upstream vendor docs for any dependency — .NET, Aspire,
  Testcontainers, MQTT, Timescale — and primary sources for domain data (Census, NREL, NOAA, EIA,
  Avista, Washington BAAJA statute text).
- Prefer newest versioned docs, release notes and changelogs. Cross-check at least two reputable
  sources when details are safety- or compatibility-sensitive.
- Record publish/release dates when relevant.

**Never answer a dependency or API question from memory.** Fetch it. For library docs, use Context7
MCP when it is available (pin with slash syntax, e.g. `/dotnet/aspire`, and name the target
version); otherwise use web search against vendor domains. Fetch minimal targeted docs and
summarize — no large dumps.

Enable web search only when it materially improves correctness (current APIs, advisories, release
notes). If a claim rests on memory and verification was available, verify it or label it
explicitly as unverified.

## Default autonomy and safety

- Default to read-only exploration and analysis.
- Prefer workspace-scoped write access; keep changes inside the repo.
- **Remote APIs: read-only calls only**, unless the user explicitly instructs otherwise. If a write
  is requested, perform a dry-run first. Never make destructive calls against remote APIs or
  production data sources.
- Domain data sources (Census, NREL, NOAA, NSRDB, EIA) are read-only fetches. Cache downloads under
  git-ignored `data/`; never re-download on every run.

## Editing files

- Make the smallest safe change that solves the issue.
- Preserve existing style and conventions.
- Prefer patch-style edits (small, reviewable diffs) over full-file rewrites.
- After changing source, run the standard checks: `dotnet format --verify-no-changes`, build, then
  the Docker-free test categories at minimum.

## Reading project documents (PDFs, uploads, long text, CSVs)

- Read the full document first.
- Draft the output.
- Before finalizing, re-read the original to verify factual accuracy, no invented details, and that
  wording/style is preserved unless a rewrite was requested.
- If paraphrasing, label it explicitly as a paraphrase.

## Secrets and sensitive data

- Never print secrets (tokens, private keys, credentials) to terminal output.
- Do not ask the user to paste secrets.
- Avoid commands that may expose them (broad env dumps, `cat ~/.ssh/*`).
- Prefer existing authenticated CLIs; redact sensitive strings in displayed output.

## Baseline workflow

Start every task by determining:

- Goal and acceptance criteria.
- Constraints (time, safety, scope).
- What must be inspected (files, commands, tests, docs).
- Whether the request depends on recency — if so, apply the sourcing rules above.
- If requirements are ambiguous, ask targeted clarifying questions before irreversible changes.

---

## `.agent/CONTINUITY.md` (REQUIRED)

Maintain a single continuity file for this workspace: `.agent/CONTINUITY.md`. It is a living
document and canonical briefing designed to survive compaction; do not rely on earlier chat or tool
output unless it is reflected there.

**At the start of each assistant turn: read `.agent/CONTINUITY.md` before acting.**

Update it only when there is a meaningful delta in:

- `[PLANS]` — a guide for the next contributor as much as a checklist for you.
- `[DECISIONS]` — all decisions made.
- `[PROGRESS]` — course changes mid-implementation: why, and the implications.
- `[DISCOVERIES]` — optimizer behavior, performance tradeoffs, unexpected bugs, inverse/unapply
  semantics that shaped the approach. Include short evidence snippets; test output is ideal.
- `[OUTCOMES]` — at completion of a major task or the full plan: what was achieved, what remains,
  lessons learned.

### Anti-drift / anti-bloat rules

- Facts only. No transcripts, no raw logs.
- Every entry includes an ISO timestamp (e.g. `2026-01-13T09:42Z`) and a provenance tag:
  `[USER]`, `[CODE]`, `[TOOL]`, `[ASSUMPTION]`.
- If unknown, write `UNCONFIRMED`. Never guess. If something changes, supersede it explicitly —
  never silently rewrite history.
- Keep the file bounded, short and high-signal. Compress older items into `[MILESTONE]` bullets as
  sections grow.

## Definition of done

A task is done when:

- the requested change is implemented, or the question is answered;
- verification is provided — build attempted (when source changed), lint run, errors/warnings
  addressed or explicitly listed and agreed as out of scope, plus tests/typecheck as applicable;
- documentation is updated for impacted areas;
- impact is explained (what changed, where, why);
- follow-ups are listed if anything was intentionally left out;
- `.agent/CONTINUITY.md` is updated if the change materially affects goal, state or decisions.

Verification claims must be earned. Do not report a build, test or benchmark as passing unless it
was actually run in this session. If it was not run, say so.

---

## REQUIRED USER ACTIONS (REQUIRED — every assistant output)

Every assistant response must end with a section titled "REQUIRED USER ACTIONS": an explicit,
ordered list of ONLY the actions that are 100% required AND that the assistant literally cannot do
itself — starting a GUI application, judging visuals or feel, physically observing hardware, or
making a decision that is genuinely the user's. Hard rules:

- NO "optional" items. If an item is optional, it is not required — omit it entirely. The word
  "optional" must never appear in this section.
- If the assistant CAN do it (run a build, run a command, check a log, read a file, verify a claim
  against upstream docs), the assistant MUST just do it and NOT list it. Never ask the user to run
  something you can run.
- Never list an action to create the appearance of diligence. Padding this section is a defect.
- If nothing is genuinely required, write exactly one line: "REQUIRED USER ACTIONS: none." Never
  omit the section; never pad it.

Each item is tagged on BOTH axes as `[prerequisite / evaluation]`, so a later agent can infer what
the test depends on and how to judge it:

  Prerequisite axis (what must already be true):
    - FOUNDATIONAL — no prerequisites; runnable right now from a clean/known state.
    - DEPENDENT(<name>) — only valid if the named prior test/step already produced a valid result;
      always name the prerequisite.

  Evaluation axis (how pass/fail is decided):
    - OBJECTIVE — deterministic, machine-checkable pass/fail (exit code, "N errors", an assertion,
      a log line present/absent). State the exact expected result.
    - JUDGMENT — requires the user to interpret behavior or make a call that is theirs to make.
      State what to look for and what "good" vs "wrong" looks like.

Format each item as:
`N. [FOUNDATIONAL|DEPENDENT(x) / OBJECTIVE|JUDGMENT] <action> — expected: <result>`

Order items so foundational/objective ones come before the dependent/judgment ones that build on
them. Include a decision the user must make (approve an approach, pick an ordering) as a JUDGMENT
item.
