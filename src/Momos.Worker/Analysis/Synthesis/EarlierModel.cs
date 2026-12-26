using Momos.Worker.Execution;

namespace Momos.Worker.Analysis.Synthesis;

/// <summary>
/// The version of the model before this analysis, as far as language-model passes wrote it. An id is derived
/// from the topic an agent named, and no agent names the same topic twice, so an analysis that is not shown the
/// ids writes everything anew: developers' verdicts are lost and a comparison of the versions says nothing.
/// Proposing something under its earlier id keeps the id.
/// </summary>
public sealed class EarlierModel(EarlierModelPayload model)
{
    private readonly List<EarlierClaimPayload> _claims = [.. model.Claims.Where(c => c.Origin == ClaimOrigin.Synthesized)];

    private readonly List<(OutlineBlockKind Kind, string Id, string Text)> _elements =
    [
        .. model.Intents.Select(i => (OutlineBlockKind.Intent, i.Id, i.Statement)),
        .. model.Decisions.Select(d => (OutlineBlockKind.Decision, d.Id, d.Summary)),
        .. model.Invariants.Select(i => (OutlineBlockKind.Invariant, i.Id, i.Statement)),
        .. model.Patterns.Select(p => (OutlineBlockKind.Pattern, p.Id, p.Name)),
        .. model.Flows.Select(f => (OutlineBlockKind.Flow, f.Id, f.Name)),
    ];

    public IEnumerable<string> Chapters => model.Outline.Select(s => s.Title);

    /// <summary>The earlier claim that <paramref name="topic"/> is the key of, or that says the same; null when it is a new one.</summary>
    public string? ClaimKey(string topic, string? statement) =>
        (_claims.Find(c => c.Key == topic.Trim()) ?? _claims.Find(c => statement is not null && Same(c.Statement, statement)))?.Key;

    public string? ElementId(OutlineBlockKind kind, string topic, string text)
    {
        var ofKind = _elements.Where(e => e.Kind == kind).ToList();
        return ofKind.Where(e => e.Id == topic.Trim()).Concat(ofKind.Where(e => Same(e.Text, text))).Select(e => e.Id).FirstOrDefault();
    }

    private static bool Same(string a, string b) => SynthesisDraft.Normalize(a) == SynthesisDraft.Normalize(b);

    public IEnumerable<string> Intents => Lines(e => e.Kind == OutlineBlockKind.Intent);

    /// <summary>The elements of one kind that <paramref name="has"/> does not find in the new model.</summary>
    public IEnumerable<string> ElementsLeft(OutlineBlockKind kind, Func<OutlineBlockKind, string, bool> has) => Lines(e => e.Kind == kind && !has(e.Kind, e.Id));

    /// <summary>The elements <paramref name="draft"/> does not hold yet.</summary>
    public IEnumerable<string> ElementsLeft(SynthesisDraft draft) => Lines(e => !draft.HasElement(e.Kind, e.Id));

    /// <summary>The claims <paramref name="draft"/> does not hold yet that a developer judged, and then those of the
    /// chapter at <paramref name="path"/>.</summary>
    public IEnumerable<string> ClaimsLeft(SynthesisDraft draft, string path)
    {
        var chapter = model.Outline.Where(s => s.Path == path).SelectMany(s => s.Blocks).Where(b => b.Kind == OutlineBlockKind.Claim).Select(b => b.Ref).ToHashSet(StringComparer.Ordinal);
        return _claims
            .Where(c => draft.FindClaim(c.Key) is null && (c.Status != ClaimStatus.Proposed || chapter.Contains(c.Key)))
            .OrderBy(c => c.Status == ClaimStatus.Proposed)
            .Select(c => $"{c.Key}{(c.Status == ClaimStatus.Proposed ? "" : $" ({c.Status} by a developer)")}: {c.Statement}{(c.Correction is null ? "" : $" — developer's correction: {c.Correction}")}");
    }

    private IEnumerable<string> Lines(Func<(OutlineBlockKind Kind, string Id, string Text), bool> which) =>
        _elements.Where(which).Select(e => $"{e.Id} {e.Kind.ToString().ToLowerInvariant()}: {e.Text}");
}
