using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Momos.Host.Tests;

/// <summary>
/// Sends each request with the key of the caller that makes it in production: a Worker on the worker
/// routes, the operator everywhere else. A test about what the endpoints do can then play both sides
/// through one client; <c>AccessTests</c> covers who is refused.
/// </summary>
public sealed partial class RoleKeyHandler : DelegatingHandler
{
    public const string WorkerKey = "test-worker-key";
    public const string OperatorKey = "test-operator-key";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isWorkerRoute = request.Method == HttpMethod.Post && WorkerRoute().IsMatch(request.RequestUri!.AbsolutePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", isWorkerRoute ? WorkerKey : OperatorKey);
        return base.SendAsync(request, cancellationToken);
    }

    [GeneratedRegex("^/(inspection-requests/(claim-next|[^/]+/(report|fail|heartbeat))|analysis-requests/[^/]+/model)$")]
    private static partial Regex WorkerRoute();
}
