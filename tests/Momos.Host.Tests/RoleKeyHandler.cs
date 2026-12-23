using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Momos.Host.Tests;

/// <summary>
/// Sends each request with the key of the caller that makes it in production: a Worker on the worker
/// routes, the operator everywhere else. A test about what the endpoints do can then play both sides
/// through one client; <c>AccessTests</c> covers who is refused. Like the Worker, it puts the number of
/// the claim it was last given on every call about that request, unless the test names one itself.
/// </summary>
public sealed partial class RoleKeyHandler : DelegatingHandler
{
    public const string WorkerKey = "test-worker-key";
    public const string OperatorKey = "test-operator-key";

    /// <summary>The name the Host knows <see cref="WorkerKey"/> by.</summary>
    public const string WorkerName = "test-worker";

    private readonly ConcurrentDictionary<string, int> _claims = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isWorkerRoute = request.Method == HttpMethod.Post && WorkerRoute().IsMatch(request.RequestUri!.AbsolutePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", isWorkerRoute ? WorkerKey : OperatorKey);
        if (isWorkerRoute && !request.RequestUri!.AbsolutePath.EndsWith("/claim-next", StringComparison.Ordinal) && request.RequestUri.Query.Length == 0)
        {
            var claim = _claims.GetValueOrDefault(request.RequestUri.Segments[^2].TrimEnd('/'), 1);
            request.RequestUri = new Uri($"{request.RequestUri}?claim={claim}");
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (request.RequestUri!.AbsolutePath.EndsWith("/claim-next", StringComparison.Ordinal) && response.IsSuccessStatusCode)
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (body.RootElement.GetProperty("request") is { ValueKind: JsonValueKind.Object } claimed)
            {
                _claims[claimed.GetProperty("id").GetString()!] = claimed.GetProperty("claim").GetInt32();
            }
        }

        return response;
    }

    [GeneratedRegex("^/(inspection-requests/(claim-next|[^/]+/(report|fail|heartbeat|commit))|analysis-requests/[^/]+/model|exam-requests/[^/]+/results)$")]
    private static partial Regex WorkerRoute();
}
