using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace Momos.Worker.Tests.Agent;

/// <summary>
/// Minimal <see cref="IChatClient"/> stub that lets the <c>IronHive.Agent</c> loop itself
/// (and, when wrapped with <c>UseFunctionInvocation()</c>, the function-invocation
/// middleware sitting in front of it) be exercised without a live LLM provider or network
/// access. Scripted with a fixed final reply plus, optionally, a sequence of responses to
/// return before it — a scripted <see cref="FunctionCallContent"/> response followed by a
/// final text response is what proves a tool call actually gets invoked end-to-end.
/// </summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly Queue<ChatResponse> _scriptedResponses;
    private readonly ChatResponse? _finalResponse;
    private readonly Exception? _finalException;

    public FakeChatClient(string reply)
        : this([], new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)))
    {
    }

    public FakeChatClient(IEnumerable<ChatResponse> responsesBeforeFinal, ChatResponse finalResponse)
    {
        _scriptedResponses = new Queue<ChatResponse>(responsesBeforeFinal);
        _finalResponse = finalResponse;
    }

    /// <summary>Throws <paramref name="finalException"/> once every scripted
    /// <paramref name="responsesBeforeFinal"/> entry is consumed, instead of returning a
    /// final response — simulates an LLM-provider failure that happens after the agent
    /// loop already made one or more tool calls.</summary>
    public FakeChatClient(IEnumerable<ChatResponse> responsesBeforeFinal, Exception finalException)
    {
        _scriptedResponses = new Queue<ChatResponse>(responsesBeforeFinal);
        _finalException = finalException;
    }

    /// <summary>The <see cref="ChatOptions"/> passed on the most recent call — lets tests
    /// verify a tool survived whatever the agent loop's <c>IToolRetriever</c> does to it
    /// before it would reach a real LLM.</summary>
    public ChatOptions? LastOptions { get; private set; }

    /// <summary>The messages passed on the most recent call.</summary>
    public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

    /// <summary>Thrown by the second call only, as a connection that drops once does.</summary>
    public Exception? FailSecondCallWith { get; init; }

    public int Calls { get; private set; }

    /// <summary>How long each call waits before answering — honouring cancellation, so a test can
    /// stand in for a slow model and observe a deadline or a shutdown cut it off.</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>When set, <see cref="Delay"/> passes on this clock at once instead of in real time.</summary>
    public FakeTimeProvider? Clock { get; init; }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        LastOptions = options;
        LastMessages = [.. messages];
        if (++Calls == 2 && FailSecondCallWith is { } failure)
        {
            throw failure;
        }

        // A real client stops on a cancelled token; so does this one.
        cancellationToken.ThrowIfCancellationRequested();
        if (Clock is not null)
        {
            Clock.Advance(Delay);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        if (_scriptedResponses.Count > 0)
        {
            return _scriptedResponses.Dequeue();
        }

        // A new one each time: the tool-calling client puts the messages of its whole turn into the response it was given.
        return _finalException is not null ? throw _finalException : new ChatResponse([.. _finalResponse!.Messages]) { Usage = _finalResponse.Usage, FinishReason = _finalResponse.FinishReason };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastOptions = options;
        ChatResponse response;
        if (_scriptedResponses.Count > 0)
        {
            response = _scriptedResponses.Dequeue();
        }
        else if (_finalException is not null)
        {
            throw _finalException;
        }
        else
        {
            response = _finalResponse!;
        }

        await Task.Yield();
        foreach (var message in response.Messages)
        {
            yield return new ChatResponseUpdate(message.Role, message.Contents);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
