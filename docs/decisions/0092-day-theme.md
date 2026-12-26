# 0092. A day theme, chosen in Settings

Status: accepted, 2026-12-25

## Context

The dashboard was dark only, which is hard to read in a bright room. The owner asked for a daytime theme
based loosely on Solarized, with colors as muted as they are now, and a tab to change it.

## Decision

- **A Settings tab offers Automatic, Night and Day in a menu.** Automatic follows the computer's light or dark
  setting and is the default (first built as "Match this computer", with Night the default). Each choice shows
  a square split into its background and accent colors.
- **The browser remembers the choice.** The server never sees it, so it changes nothing for other viewers.
  `theme.js` applies it before the page is drawn, so there is no flash of the other theme.
- **Day uses Solarized Light's paper, blue-gray ink and accent hues.** Several are darker than the original,
  because its accents are too faint for small text and thin lines on that paper. Each power color keeps its
  hue: solar green, battery magenta, grid violet, VPP cyan.
- **The map has its own half of each theme** in `map.js`, because it is not drawn with CSS. Its key reads the
  same values, so the two cannot disagree. By day, white clouds pass over pale green ground.

## Consequences

- A new color needs a value in both themes. Page colors are variables at the top of `app.css`.
- The theme does not follow the simulated time of day: a fast run would flip it every few seconds.
