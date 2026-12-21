using System.Diagnostics;
using System.Net.Sockets;
using Xunit;

namespace Dashboard.E2E.Tests;

/// <summary>
/// Runs the real <c>Dashboard</c> binary as its own process, with no Aspire, no Mosquitto, no
/// TimescaleDB - just enough configuration for it to start. <c>BackendClient</c> tolerates every
/// backend being unreachable per call (decision 0069), so the three <c>services:*:http:0</c> keys
/// only need to be syntactically valid URIs, not reachable ones. Used by tests that exercise the
/// map renderer itself (<see cref="MapResponsivenessTests"/>), which needs a real browser hitting a
/// real page but has no need for the full stack.
/// </summary>
public sealed class StandaloneDashboardFixture : IAsyncLifetime
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    private Process? _process;
    private readonly System.Text.StringBuilder _output = new();

    public Uri BaseAddress { get; private set; } = null!;

    /// <summary>Everything the process has written to stdout/stderr so far, for diagnosing a
    /// failure that happened server-side (a Blazor Server circuit's own exceptions are not sent
    /// to the client by default).</summary>
    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    public async ValueTask InitializeAsync()
    {
        int port = GetFreeTcpPort();
        BaseAddress = new Uri($"http://127.0.0.1:{port}");
        string dashboardDll = Path.Combine(
            RepositoryLocator.Root, "src", "Dashboard", "bin", Configuration, "net11.0", "Dashboard.dll");
        if (!File.Exists(dashboardDll))
        {
            throw new FileNotFoundException(
                $"Dashboard was not built at {dashboardDll}. Build SpokaneVpp.sln first.", dashboardDll);
        }

        ProcessStartInfo startInfo = new("dotnet", $"\"{dashboardDll}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.EnvironmentVariables["ASPNETCORE_URLS"] = BaseAddress.ToString();

        // Confirmed directly (decision 0071), not just empirically: in Production, blazor.web.js
        // never even issues the "/_blazor/negotiate" POST, let alone opens a WebSocket - no
        // exception, no console error, nothing to catch, just silence. Dashboard/Program.cs now
        // forces Development for the real app too (AppHost's WithEnvironment on the dashboard
        // resource), so this mirrors production configuration rather than diverging from it.
        startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development";

        startInfo.EnvironmentVariables["services__sim-host__http__0"] = "http://127.0.0.1:1";
        startInfo.EnvironmentVariables["services__vpp-ingest__http__0"] = "http://127.0.0.1:1";
        startInfo.EnvironmentVariables["services__market-sim__http__0"] = "http://127.0.0.1:1";

        _process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the Dashboard process.");

        // Drained continuously, not read once at the end: an unread redirected stream fills its
        // OS pipe buffer and blocks the child process's own Console writes once full.
        _process.OutputDataReceived += (_, args) => AppendOutput(args.Data);
        _process.ErrorDataReceived += (_, args) => AppendOutput(args.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        await WaitUntilAliveAsync(TestContext.Current.CancellationToken);
    }

    private void AppendOutput(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_output)
        {
            _output.AppendLine(line);
        }
    }

    private async Task WaitUntilAliveAsync(CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StartupTimeout);
        using HttpClient client = new() { BaseAddress = BaseAddress };

        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();

            if (_process!.HasExited)
            {
                throw new InvalidOperationException(
                    $"Dashboard exited early with code {_process.ExitCode}: {Output}");
            }

            try
            {
                using HttpResponseMessage response =
                    await client.GetAsync(new Uri("/alive", UriKind.Relative), deadline.Token);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet - retry until the deadline.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
        }
    }

    private static int GetFreeTcpPort()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        return ((System.Net.IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
        }

        _process?.Dispose();
        return ValueTask.CompletedTask;
    }
}
