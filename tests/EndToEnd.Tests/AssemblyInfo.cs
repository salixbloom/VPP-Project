using System.Runtime.CompilerServices;
using EndToEnd.Tests;

// Dashboard.E2E.Tests starts the same stack through AppHostFixture.
[assembly: InternalsVisibleTo("Dashboard.E2E.Tests")]
[assembly: ShowHostLogOnFailure]
