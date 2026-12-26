# 0091. The dashboard looks like a utility control desk

Status: accepted, 2026-12-25

## Context

The dashboard worked, but looked like a generic web app: rounded cards inside cards, a pill badge,
underlined tabs, the system font and an emoji for the weather. Nothing about it said power grid.

## Decision

- **One panel divided by hairlines**, with square corners and no cards. Areas share edges, and the map runs
  to the edges of its column.
- **The header is an instrument strip.** Its last window is the alarm: dark while all is well, amber for a
  warning, red for a problem. Selected tabs and toggles light up the same way as each other.
- **Dials carry a scale**, with a mark every tenth.
- **The dark ground is the map's blue-green** instead of a neutral gray. Power colors keep their meaning and
  values (decision 0079); they were checked again on the new ground.
- **Barlow Semi Condensed**, which takes after road signs and equipment plates, and has equal-width digits so
  live numbers do not jitter. Three weights, 67 KB, served from `wwwroot/vendor/barlow` under the SIL Open
  Font License, so the page asks no outside service for anything.
- **Weather icons are drawn as lines.** Weather characters turn into emoji on some computers.
- **The map's key uses swatches**, and its explanation moved below it.

## Consequences

- Colors, spacing and type are set once as variables at the top of `app.css`.
- A full amber or red window is loud on purpose. Keep it for states somebody should act on.
- Only Latin letters are included; anything else falls back to the system font.
