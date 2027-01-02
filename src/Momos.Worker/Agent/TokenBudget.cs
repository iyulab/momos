namespace Momos.Worker.Agent;

/// <summary>
/// A token allowance for the model calls made inside a scope, optionally nested in a larger one:
/// every token charged to a budget is charged to its parent too, and a budget is spent once it or
/// any ancestor is. <see cref="UsageLimitingChatClient"/> enforces whichever budget is current, so
/// a caller bounds a stretch of work by entering a budget around it — the per-loop
/// <c>UsageLimiter</c> reset that inspections rely on cannot carry an allowance across loops.
/// </summary>
public sealed class TokenBudget
{
    private static readonly AsyncLocal<TokenBudget?> Ambient = new();

    /// <summary>How many tokens the server had kept count as one: a tenth is what hosted models commonly charge for them.</summary>
    private const int CachedPerToken = 10;

    private readonly TokenBudget? _parent;
    private long _used;
    private long _cached;
    private int _calls;
    private long _callTicks;
    private int _timedCalls;

    public TokenBudget(long limit, TokenBudget? parent = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        Limit = limit;
        _parent = parent;
    }

    /// <summary>The budget model calls on this async flow are charged to, or null outside any scope.</summary>
    public static TokenBudget? Current => Ambient.Value;

    public long Limit { get; }

    public long Used => Interlocked.Read(ref _used);

    /// <summary>Tokens of the input that the model's server had kept from the call before.</summary>
    public long Cached => Interlocked.Read(ref _cached);

    /// <summary>Model calls charged so far.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Model calls timed so far: those that failed or were cut off as well, which are not charged.</summary>
    public int TimedCalls => Volatile.Read(ref _timedCalls);

    /// <summary>How long a model call took on average, or zero before the first.</summary>
    public TimeSpan AverageCall => TimedCalls is > 0 and var calls ? TimeSpan.FromTicks(Interlocked.Read(ref _callTicks) / calls) : TimeSpan.Zero;

    /// <summary>Tokens left before this budget or any ancestor is spent; never negative.</summary>
    public long Remaining => Math.Max(0, Math.Min(Limit - Used, _parent?.Remaining ?? long.MaxValue));

    public bool IsExhausted => Used >= Limit || _parent?.IsExhausted == true;

    /// <summary>Makes <paramref name="budget"/> current until the returned scope is disposed, then
    /// restores whatever was current before.</summary>
    public static IDisposable Enter(TokenBudget budget)
    {
        var previous = Ambient.Value;
        Ambient.Value = budget;
        return new Scope(previous);
    }

    /// <summary>Charges one model call.</summary>
    /// <param name="tokens">Everything that went in and came out.</param>
    /// <param name="cached">What of it the server had kept from an earlier call. Every round of a conversation sends the whole of it
    /// again, and what is kept costs the server next to nothing: counted in full, it ended inspections after a third of their time.</param>
    public void Charge(long tokens, long cached = 0)
    {
        cached = Math.Clamp(cached, 0, tokens);
        Interlocked.Add(ref _used, tokens - cached + (cached / CachedPerToken));
        Interlocked.Add(ref _cached, cached);
        Interlocked.Increment(ref _calls);
        _parent?.Charge(tokens, cached);
    }

    /// <summary>Records how long one model call took, however it ended.</summary>
    public void RecordCall(TimeSpan took)
    {
        Interlocked.Add(ref _callTicks, took.Ticks);
        Interlocked.Increment(ref _timedCalls);
        _parent?.RecordCall(took);
    }

    private sealed class Scope(TokenBudget? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
