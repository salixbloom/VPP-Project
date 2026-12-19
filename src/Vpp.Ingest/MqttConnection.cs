using MQTTnet;

namespace Vpp.Ingest;

/// <summary>
/// The connect-with-retry loop every subscriber in this project needs, factored out once a third
/// and fourth subscriber (<see cref="ClockSubscriber"/>, <see cref="RegistrySubscriber"/>) were
/// about to duplicate what <see cref="TelemetrySubscriber"/> and <see cref="MeterSubscriber"/>
/// already had identically.
/// </summary>
internal static class MqttConnection
{
    private const int MaxConnectAttempts = 30;

    /// <summary>Connects, retrying on failure up to <see cref="MaxConnectAttempts"/> times with a
    /// 1-second delay between attempts.</summary>
    /// <param name="onConnected">Called with the host and port after a successful connect, for logging.</param>
    /// <param name="onRetry">Called with the host, port, attempt number and failure reason before
    /// each retry, for logging.</param>
    public static async Task ConnectWithRetryAsync(
        IMqttClient client,
        MqttClientOptions options,
        string host,
        int port,
        Action<string, int> onConnected,
        Action<string, int, int, string> onRetry,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await client.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
                onConnected(host, port);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= MaxConnectAttempts)
                {
                    throw;
                }

                onRetry(host, port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
