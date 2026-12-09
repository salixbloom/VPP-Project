# 0030. Protobuf contracts: Google.Protobuf, proto3, versioned package

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.4 requires `.proto` definitions, MQTT topic constants, serializer helpers with pooled
buffers, and `buf breaking` in CI. That fixes several choices at once, and they are hard to change
later: the wire format is the one thing both the simulation and the VPP side depend on, and
`PLAN.md` guiding principle 2 is "contracts first".

## Decision

- **`Google.Protobuf` 3.36.2 with `Grpc.Tools` 2.86.0** for codegen, not `protobuf-net`. The
  `.proto` file is the source of truth, which is what `buf` operates on; `protobuf-net`'s
  code-first model would make `buf lint`/`buf breaking` meaningless.
- **proto3**, package **`spokanevpp.v1`**, in `src/Contracts/proto/spokanevpp/v1/`, with
  `option csharp_namespace = "Contracts.V1"`. The directory mirrors the package because buf's
  `STANDARD` lint requires it, and the `v1` suffix satisfies `PACKAGE_VERSION_SUFFIX` - which also
  means a future incompatible schema becomes `v2` alongside, rather than a breaking edit.
- `GrpcServices="None"`: these are messages only. No RPC.
- **Field types follow the conventions** rather than protobuf habit: `uint32` ids
  ([0005](0005-ids.md)), `int64` sim-time seconds ([0003](0003-sim-time.md)), `float` for
  instantaneous state and `double` for accumulated energy ([0007](0007-number-types.md)).
- **`PooledMessage` is a `ref struct`.** Serialization rents from `ArrayPool<byte>.Shared`, and
  making the handle a `ref struct` means the compiler forbids capturing, boxing, or holding it
  across an `await` - a borrowed array cannot escape. That is stronger than documenting the rule.
- **`ContractFormatException`** wraps `InvalidProtocolBufferException`, so callers do not take a
  compile-time dependency on the wire library to handle bad input.
- **`buf.yaml` v2**, module `src/Contracts/proto`, `STANDARD` lint, `FILE` breaking.

### One deliberate departure from the sign convention

[0001](0001-sign-convention.md) keeps instantaneous power signed - positive imports, negative
exports. `MeterInterval` instead carries **`import_kwh` and `export_kwh` as separate non-negative
magnitudes**, because settlement bills import and credits export at different rates, so a single
netted figure cannot be settled. `Units.ToGridImportKw`/`ToGridExportKw` perform that split, and
`NetKwFromImportExport` reverses it. Signed power remains the rule everywhere else.

## Consequences

- Generated code lands in `obj/`, is never committed, and is regenerated every build, so the
  `.proto` files are unambiguously the source of truth. `CS1591` is suppressed for the project
  since generated code carries no XML docs.
- A subscriber cannot interpret telemetry without the registry, by design ([0005](0005-ids.md)).
- Pooled serialization is verified to allocate **zero** bytes over 1,000 messages. Note that
  measuring this requires no allocating assertion inside the loop - an earlier version of the test
  called Shouldly there and measured 128 bytes per iteration of its own overhead.
- **`buf lint` PASSED on the first real run** (`proto.yml`, commit `980e0c2`), confirming the v2
  `buf.yaml` and the `STANDARD` ruleset. The offline hand-check - package/directory match,
  `_UNSPECIFIED` zero values, enum value prefixes, lower_snake_case - turned out to be correct.
- **`buf breaking` FAILED on that run. The cause recorded here previously was WRONG.** The job
  log - readable only once the repository was public and a token with `Actions: Read` existed -
  says:

  ```
  Failure: could not clone file:///home/runner/work/VPP-Project/VPP-Project/.git: exit status 128
  fatal: couldn't find remote ref develop
  ```

  It was **a missing git ref, not a missing baseline**. `actions/checkout` with `fetch-depth: 0`
  fetches history and tags for the checked-out ref but does **not** create refs for other
  branches, so `--against '.git#branch=develop'` asked buf to resolve a ref absent from the clone.
  The earlier entry claimed a bootstrap condition - "develop has no buf.yaml" - inferred from the
  step boundary plus a verified-empty baseline. It was plausible and it was fiction.
- **The first fix therefore worked for the wrong reason.** Switching the push baseline to `HEAD~1`
  succeeded because that commit is already present locally, not because of anything to do with
  bootstrapping. The `pull_request` path was left resolving `origin/<base_ref>`, subject to the
  same missing-ref problem.
- **Current behaviour:** the baseline is **fetched**, not merely named - on a pull request the base
  branch is fetched explicitly before buf runs; on a push `HEAD~1` is used, since a branch name
  there resolves to the pushed commit and would compare the branch against itself. A baseline that
  genuinely lacks `buf.yaml` still skips with a `::warning::`, the real bootstrap case.
  **The `pull_request` path remains unverified** - it needs an actual pull request to exercise.

## Enforcement

`Contract`-category tests in `tests/Contracts.Tests`, all proven non-vacuous by renumbering a field
in `clock.proto`, which failed three of them at once:

| Test | What it catches |
|---|---|
| Round-trip property tests per message type | asymmetric serialization bugs |
| `WireFormatSnapshotTests` (Verify) | any change to the encoded bytes, visible as a diff in review |
| `BackwardCompatibilityTests` | **old data becoming unreadable** - the one that matters most |
| `MalformedInputTests` | random and truncated input crashing, or leaking a protobuf exception |
| `TopicTests` / `TopicPropertyTests` | topic build/parse across the full `uint` range, wildcards and malformed input rejected |
| `PooledSerializerTests` | per-message allocation |

Plus `buf breaking` in `proto.yml`, once it has run.
