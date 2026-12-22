using System.Runtime.CompilerServices;

// BackendClient, SyntheticLayout and MapBroadcastService are internal because CA1515 is correct
// for an application assembly. Dashboard.Tests needs to exercise components that depend on them
// (SimControls injects BackendClient; MapView depends on the map's JS interop boundary, not this
// assembly's internals, but SyntheticLayout's own tests do), so it is granted access rather than
// the types being made public purely for testing.
[assembly: InternalsVisibleTo("Dashboard.Tests")]
[assembly: InternalsVisibleTo("Dashboard.E2E.Tests")]
