# 0017. Verify, under the publisher's SmallRevenue exemption

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` names Verify for snapshot and approval tests, needed from 0.4 (serialized byte layout) and
1.7 (parsed samples). Every available `Verify.XunitV3` version in the 33.x line fails the build with
SponsorCheck **SC021**: "No license specified. Package 'Verify' requires a SponsorCheck license
property." Pinning back does escape it - 32.0.0 builds clean - but the project is a personal,
non-revenue one, which the publisher exempts outright.

## Decision

Use current **`Verify.XunitV3` 33.9.0** and declare the publisher's own exemption in
`tests/Directory.Build.props`:

```xml
<Verify_SponsorshipExemption>SmallRevenue</Verify_SponsorshipExemption>
<Verify_SponsorshipExemptionUntil>2027-12</Verify_SponsorshipExemptionUntil>
```

The publisher's term is "Consumers under US$10,000 annual gross revenue are exempt". The owner
confirmed this is a personal project with no revenue.

## Consequences

- **The exemption is time-bounded to at most 12 months. RENEW BEFORE 2027-12** or every build starts
  failing SC021 again. Alternatives at that point: renew the date, switch to `OpenSource` if the repo
  is public, sponsor, or pin to 32.0.0 (pre-SponsorCheck, verified building).
- `Verify_SponsorshipLicenseIgnored` was **not** used: the package itself describes it as accepting
  that the build is in breach of the licence.

## Enforcement

`tests/Contracts.Tests/VerifyToolingSmokeTests.cs` proves the stack works end to end: the first run
failed with `VerifyException` and wrote a `.received.txt`, the content was reviewed and approved to
`.verified.txt`, and corrupting the snapshot makes the test fail. Delete that smoke test once real
0.4 snapshot tests exist.

**Never hand-edit a snapshot.** Verify emits UTF-8 **with BOM** and **LF**, and compares byte for
byte; editing one dropped the BOM and rewrote the newlines, leaving the test red with visually
identical text. Approve by moving the generated `.received.*` file.

**Update 2026-12-27:** the smoke test is gone. `WireFormatTests` now does this job.
