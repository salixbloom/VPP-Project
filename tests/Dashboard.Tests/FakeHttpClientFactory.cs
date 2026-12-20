using System.Net;

namespace Dashboard.Tests;

/// <summary>
/// A minimal <see cref="IHttpClientFactory"/> double so <c>BackendClient</c> - a concrete, sealed
/// class, not an interface - can be exercised against a controlled response without a mocking
/// library. Mirrors the project's "no heavy mocking frameworks" stance (Testcontainers over mocks
/// elsewhere): this is a real <see cref="HttpClient"/> whose transport is swapped out.
/// </summary>
internal sealed class FakeHttpClientFactory(HttpStatusCode statusCode, string jsonBody) : IHttpClientFactory
{
    public string? LastRequestedPath { get; private set; }

    public HttpMethod? LastRequestedMethod { get; private set; }

    public HttpClient CreateClient(string name)
    {
        // HttpClient(HttpMessageHandler) takes ownership of the handler and disposes it when the
        // client itself is disposed - CA2000 cannot see that ownership transfer across the
        // constructor boundary.
#pragma warning disable CA2000
        return new HttpClient(new RecordingHandler(this, statusCode, jsonBody))
        {
            BaseAddress = new Uri("http://backend-under-test/"),
        };
#pragma warning restore CA2000
    }

    private sealed class RecordingHandler(FakeHttpClientFactory owner, HttpStatusCode statusCode, string jsonBody)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner.LastRequestedPath = request.RequestUri?.PathAndQuery;
            owner.LastRequestedMethod = request.Method;

            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }
    }
}
