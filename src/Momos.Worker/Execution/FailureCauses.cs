using System.ClientModel;
using System.Net;
using IronHive.Abstractions.Exceptions;
using YEnclave;

namespace Momos.Worker.Execution;

/// <summary>A run that cannot go on, where the code that stopped it knows the cause.</summary>
public sealed class RunFailedException(string message, FailureCause cause, Exception? inner = null) : InvalidOperationException(message, inner)
{
    public FailureCause Cause => cause;
}

/// <summary>
/// Names the cause of a failed run from what the Worker knows about it. A failure nobody can place
/// is <see cref="FailureCause.Unclassified"/>; the reason text still says what happened.
/// </summary>
public static class FailureCauses
{
    // What git prints when the clone never reached the server.
    private static readonly string[] UnreachableSignals =
    [
        "Could not resolve host",
        "Failed to connect to",
        "Connection timed out",
        "Connection refused",
        "Could not connect to server",
        "The requested URL returned error: 5",
    ];

    public static FailureCause Of(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case RunFailedException known:
                    return known.Cause;
                case UnisolatedExecutionRuntimeException:
                    return FailureCause.SandboxPolicy;
                // A timeout of one call: a shutdown never gets as far as being reported.
                case TimeoutException or OperationCanceledException or RateLimitException or BillingException:
                case EnclaveException enclave when IsServiceFailure((HttpStatusCode)enclave.Status):
                case HttpRequestException http when IsServiceFailure(http.StatusCode):
                case ClientResultException model when IsServiceFailure(model.Status == 0 ? null : (HttpStatusCode)model.Status):
                    return FailureCause.Environment;
            }
        }

        return FailureCause.Unclassified;
    }

    public static FailureCause OfClone(string? gitError, GitCredential? credential)
    {
        if (GitCloneCommand.DescribeAccessFailure(gitError, credential) is not null)
        {
            return FailureCause.SandboxPolicy;
        }

        return gitError is not null && UnreachableSignals.Any(s => gitError.Contains(s, StringComparison.OrdinalIgnoreCase))
            ? FailureCause.Environment
            : FailureCause.Unclassified;
    }

    // No answer, or one that says the service cannot serve this Worker now. Any other status is
    // about what was sent, which is nobody's environment.
    private static bool IsServiceFailure(HttpStatusCode? status) =>
        status is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)status >= 500;
}
