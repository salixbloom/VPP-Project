# 0052. Encode Section 2108 as enacted, not as drafted

- **Status:** Accepted
- **Date:** 2026-12-15

## Context

`PLAN-phase2.md` encodes BAAJA Section 2108 from analysis of the **September 30, 2026 draft**, and
makes step 2.0 a gate: check the draft rules against the enacted text "before anything is built on
them". BAAJA was signed **2026-12-03**. Everything downstream of 2.0 - the eligibility engine,
pooling minimums, the bid optimizer's constraints, every headline study - reads the
`RtoBaaja2108` profile, so a wrong rule here is a wrong result everywhere.

The check found **three differences**. One is a new bound, one is a changed effective date, and one
is a change in what the rule actually tests.

| Rule | September 30 draft | Enacted |
|---|---|---|
| Facility rating | "at least 5 kW" | **5 kW to 5 MW** - a maximum was added |
| 15-minute test | "brought **online** within 15 minutes" | "**deliver electricity** within 15 minutes" |
| Market-practice prohibitions | immediate | effective **18 months** after enactment |

Unchanged: the two-facility / 100 kW aggregation minimum; energy, capacity and ancillary services
market access; the bar on conditioning capacity participation on energy participation; the
no-double-compensation rule for the same service in the same interval; utility duties with a
safety-and-reliability carve-out. Compliance timeline: transmission organizations file within 180
days, FERC has 180 days to approve or modify, implementation within 18 months.

**`UNCONFIRMED` - the statute text itself has not been read.** `congress.gov/crs-product/R49506`
returned HTTP 403, and the enacted bill runs past 1,400 pages, which the owner declined to spend
context on ([USER] 2026-12-15). The three differences rest on two independent law-firm analyses of
the **enacted** law that agree on both the 5 MW ceiling and the delivery phrasing (Sidley; Foley
Hoag, whose piece is specifically about draft-to-enacted changes). That meets `AGENTS.md`'s
two-reputable-source cross-check but **not** its preference for primary sources. A first reading of
the section text supersedes this record.

A trap worth recording: the most detailed public summary of §2108 describes the **Senate bill**,
not the enacted law, and reads as authoritative. It states "at least 5 kilowatts" with no ceiling -
the draft rule. Checking a source's vintage is part of this step.

## Decision

`RtoBaaja2108` encodes the enacted rules. Two of the three differences settle by themselves; the
third does not, and is decided here.

**1. Facility rating is `[5 kW, 5 MW]`.** Mechanical. The ceiling will not bind on a residential
fleet, and it is encoded anyway, because a rule that happens not to bite is still the rule - and
Phase 5's adoption sweeps may introduce aggregated community storage that reaches it.

**2. "Deliver electricity within 15 minutes" means *some* dispatchable reduction, not full rated
capacity** ([USER] 2026-12-15). The statute does not say how much, and the two readings select
different fleets: full-rated-capacity-in-15-minutes admits batteries and little else, while
any-dispatchable-reduction keeps thermostats and water heaters in scope. This is the permissive
reading, and it is a **config flag**, alongside the thermostat and standalone-solar flags
`PLAN-phase2.md` 2.0 already calls for - so the strict reading is a parameter sweep in 5.4's rule
sensitivity study, not a rewrite.

Note what this does *not* resolve: the change still tilts toward fast resources, because a device
must deliver *something* within 15 minutes. A water heater mid-recovery with a satisfied tank has
no reduction to give. Eligibility therefore becomes **state-dependent in a way the draft's
readiness test was not** - a device can be eligible at 14:00 and ineligible at 14:05 with no
change in its configuration. 2.4's reason codes must distinguish "ineligible by rating" from
"ineligible by deliverability right now", or the dashboard will show devices flickering with no
explanation.

**3. Market access is modelled as available throughout the study period, and the 18-month date is
recorded rather than enforced.** The owner had no view here ([USER] 2026-12-15), so the reasoning
is set out to be argued with.

The headline studies replay **June 2021** and **January 2024**. Eighteen months after a 2026-12-03
enactment is roughly **June 2028**, so enforcing the real effective date as a gate would make every
headline study return zero - market access would not exist on any date the project studies. That
is not a conservative choice, it is a broken one.

The deeper reason: `RtoBaaja2108` is a **counterfactual**, and the question it asks is "what would
a Spokane VPP have been worth during these events had market access existed". The 18-month rollout
is a fact about the real world's transition, not about the counterfactual world. Gating on it
conflates "when does this start paying" with "what is it worth" - two separate questions that want
two separate studies.

So the profile carries a `MarketAccessEffectiveDate`, defaulting to unset (always available) for
counterfactual studies, and settable to 2028-06-03 for a future rollout-timing study. The real
date is thereby preserved in configuration instead of lost.

## Addendum, 2026-12-15: the interconnection duty has no deadline, and state law can condition it

Two corrections found while answering "what does the timely interconnection duty mean exactly".

**Section 2108 quantifies no interconnection deadline, and the sources disagree about how strong
the duty is.** What every source agrees on: no number and no timeframe appears. Beyond that they
diverge, and an earlier version of this addendum picked a side without saying so.

- Several summaries - including one of the **enacted** law - render an **affirmative** duty:
  utilities "must interconnect wholesale-eligible behind-the-meter resources **in a timely way**,
  allow them to export, accept the same metering and telemetry data the wholesale market uses".
- One firm renders it as **non-blocking only**: "prevent distribution utilities from blocking DER
  participation", with no deadline specified and timing left to **state law and state regulation**
  rather than FERC.

These differ in force, not just wording. An unquantified affirmative "timely" duty is an obligation
a regulator could enforce case by case; a non-blocking duty is weaker. **Which it is remains
`UNCONFIRMED`** and needs the section text. What follows for the model is the same under either
reading, because neither supplies a number to encode. `RulesProfile`
briefly carried a 90-day default on the strength of that paraphrase, which had the model enforcing a
federal rule that does not exist; it is now null under both profiles, with a `Regulatory` test
pinning the *absence* of a federal deadline, since the likeliest future error is "restoring" a
plausible number. The field survives for a WUTC-derived study, labelled a state-regulation
assumption.

**`UNCONFIRMED` and material for this project: state law may override the utility duties.** One
analysis renders the duty as preventing utilities from blocking participation "unless barred by
state law or state regulation provides otherwise". If that carve-out is in the enacted text, then
`MustAllowExports`, `MustAcceptMarketTelemetry` and the veto limit are **not** federal absolutes for
a Washington fleet - Washington law or a WUTC rule could condition them, and `RtoBaaja2108` would be
assuming a preemption it does not have. That is a live question for the headline comparison, not a
detail. Resolving it needs the section text or Washington-specific analysis; until then the profile
models the duties as absolute and this record says it may be wrong.

## Consequences

The eligibility engine needs a deliverability test against live device state, not just a
configuration check, and that test is the engine's most expensive predicate. 2.2's confidence decay
feeds it directly: a stale device has unknown deliverability, which the permissive reading must not
silently treat as "some reduction".

Every study under `RtoBaaja2108` is, by construction, a counterfactual about market design and not
a forecast of post-2028 revenue. 5.5's write-up must say so plainly, or the headline number will be
read as a prediction.

Revisit if: the section text is read and contradicts any row above; FERC's approved tariffs define
the 15-minute delivery test quantitatively, which would replace this record's config flag with a
number; or a study needs the rollout timing, which the `MarketAccessEffectiveDate` knob already
admits without a code change.

## Enforcement

`Regulatory` tests, per `PLAN-phase2.md`'s rule that each test names the section it encodes:
table-driven cases at 4.99 / 5.00 / 5.01 kW **and** at 4.99 / 5.00 / 5.01 MW for the new ceiling;
99.9 / 100 / 100.1 kW aggregations; and 14:59 / 15:00 delivery times. A test asserting that
toggling the deliverability flag changes eligibility for thermostats and water heaters and nothing
else. A test that a stale device is never counted as deliverable under either reading.

The `UNCONFIRMED` status above is enforced only by review - no test can detect that a rule was
transcribed from a secondary source.
