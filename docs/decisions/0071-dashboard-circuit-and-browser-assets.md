# 0071. Interactive dashboard startup and browser assets

Status: Accepted
Date: 2026-12-20

## Context and decision

The operator page loaded its static prerendered markup, but tabs and controls
sometimes remained inert. Running the real AppHost in Claude's reproduction
showed a missing Blazor negotiation request with the Production dashboard
environment. The tested AppHost now explicitly selects Development for its
local operator dashboard, matching its standalone browser fixture. Detail
errors are enabled only in Development.

The interactive page starts its view polling in the first interactive
`OnAfterRender` and marks the tab navigation ready at that boundary. Browser
tests wait on that marker. Static fleet content can arrive before a circuit is
ready, so waiting on a data value alone was insufficient. One renderer test
also counted points in a different JavaScript task from rendering them, allowing
a live empty broadcast to replace its test snapshot. The test now waits for
WebGL initialization and measures the render and count in one task.

The map imports its ES module through Blazor's JS interop. SignalR 8.0.7 is
served from the dashboard's static assets. It is the same version the page
previously loaded from a CDN. The pinned npm package's SHA-512 integrity was
verified before extracting the browser build. SHA-256 for `signalr.min.js` is
`e28a720a359b37cb015758d543f908730ed5bbe478db09506bb6887f18313538`.
The versioned upstream MIT license and package third-party notices accompany it.

## Consequences

The map remains visible above seven tabs. Polling of tab-specific data is
limited to the selected view, and the device table displays a page at a time.
Controls display the HTTP result. Playwright exercises the real app's interactive
circuit, including the default stub's live map.
