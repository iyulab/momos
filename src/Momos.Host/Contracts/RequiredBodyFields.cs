using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Diagnostics;

namespace Momos.Host.Contracts;

/// <summary>
/// Holds request bodies to what their contracts declare: a field whose type does not allow null must be
/// there and must not be null. Without it the serializer passes null on, and the endpoint that relies
/// on the declaration fails with a server error instead of telling the caller what is missing.
/// </summary>
internal static class RequiredBodyFields
{
    public static void Hold(JsonSerializerOptions options)
    {
        options.RespectNullableAnnotations = true;
        options.TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(Apply);
    }

    // Nullable fields and fields with a default stay optional. Only reading is held to the declaration: a
    // response is written as it is.
    private static void Apply(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            property.IsGetNullable = property.IsGetNullable || !property.PropertyType.IsValueType;
            if (property.AssociatedParameter is { HasDefaultValue: false, IsNullable: false } && !property.PropertyType.IsValueType)
            {
                property.IsRequired = true;
            }
        }
    }
}

/// <summary>Tells the caller what was wrong with a request that could not be read.</summary>
internal sealed class UnreadableRequestHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException unreadable)
        {
            return ValueTask.FromResult(false);
        }

        httpContext.Response.StatusCode = unreadable.StatusCode;
        return problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = { Status = unreadable.StatusCode, Title = "The request could not be read.", Detail = unreadable.InnerException is JsonException json ? json.Message : unreadable.Message },
        });
    }
}
