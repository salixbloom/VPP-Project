using System.Runtime.CompilerServices;

// BackendClient and MapBroadcastService are internal because CA1515 is correct for an application
// assembly. Dashboard.Tests needs to exercise them (SimControls injects BackendClient, and
// MapSnapshotTests calls MapBroadcastService), so it is granted access rather than the types being
// made public purely for testing.
[assembly: InternalsVisibleTo("Dashboard.Tests")]
[assembly: InternalsVisibleTo("Dashboard.E2E.Tests")]
