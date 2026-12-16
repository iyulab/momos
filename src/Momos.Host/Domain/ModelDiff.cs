using System.Globalization;

namespace Momos.Host.Domain;

public sealed record FieldChange(string Field, string Before, string After);

/// <summary>A model element by <see cref="Kind"/> (component, relation, pattern, decision, intent,
/// flow, invariant) and the id it is recognized by across versions.</summary>
public sealed record ElementRef(string Kind, string Id, string Label);

public sealed record ElementChange(string Kind, string Id, string Label, IReadOnlyList<FieldChange> Fields);

public sealed record ClaimRef(string Key, ClaimTier Tier, string Statement);

/// <summary>A claim that kept its key but not its wording. <paramref name="EarlierStatus"/> is the
/// verdict the earlier wording had; it does not carry over to the new one.</summary>
public sealed record ClaimRestatement(string Key, string Before, string After, ClaimStatus EarlierStatus);

public sealed record ClaimRegrade(string Key, string Statement, ClaimTier TierBefore, ClaimTier TierAfter, ClaimConfidence ConfidenceBefore, ClaimConfidence ConfidenceAfter);

/// <param name="GapsOpened">Areas the later version left unread and the earlier one did not. Null,
/// like <paramref name="GapsClosed"/>, when either version recorded no coverage.</param>
public sealed record ModelDiff(
    int FromVersion, string FromCommit, int ToVersion, string ToCommit,
    IReadOnlyList<ElementRef> AddedElements, IReadOnlyList<ElementRef> RemovedElements, IReadOnlyList<ElementChange> ChangedElements,
    IReadOnlyList<ClaimRef> AddedClaims, IReadOnlyList<ClaimRef> RemovedClaims,
    IReadOnlyList<ClaimRestatement> RestatedClaims, IReadOnlyList<ClaimRegrade> RegradedClaims,
    IReadOnlyList<ElementRef> NewUnrecordedDecisions, IReadOnlyList<ElementChange> RationalesRecorded,
    IReadOnlyList<CoverageGap>? GapsOpened, IReadOnlyList<CoverageGap>? GapsClosed,
    IReadOnlyList<string> SectionsAdded, IReadOnlyList<string> SectionsRemoved);

/// <summary>
/// What changed between two versions of a project's model, compared by the identifiers the analysis
/// derives deterministically — element ids, claim keys, relation ends, unread areas, chapter paths —
/// so the same thing is recognized across versions. Nothing is paired by guesswork: an element whose
/// id changed is reported as removed and added.
/// </summary>
public static class ModelDiffer
{
    public static ModelDiff Compare(ProjectModel from, ProjectModel to)
    {
        var before = Elements(from, to);
        var after = Elements(to, from);
        var oldClaims = from.Claims.DistinctBy(c => c.Key).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var newClaims = to.Claims.DistinctBy(c => c.Key).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var kept = newClaims.Values.Where(c => oldClaims.ContainsKey(c.Key)).OrderBy(c => c.Key, StringComparer.Ordinal).ToList();

        var added = Sorted(after.Where(e => !before.ContainsKey(e.Key)).Select(e => e.Value.Ref));
        var changed = after
            .Where(e => before.ContainsKey(e.Key))
            .Select(e => new ElementChange(e.Value.Ref.Kind, e.Value.Ref.Id, e.Value.Ref.Label, Changes(before[e.Key].Fields, e.Value.Fields)))
            .Where(c => c.Fields.Count > 0)
            .OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Label, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();
        var unrecorded = to.Decisions.Where(d => d.Rationale == ModelDecision.Unrecorded).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        var gaps = from.Coverage is not null && to.Coverage is not null;
        var oldPaths = from.Outline.Select(s => s.Path).ToList();
        var newPaths = to.Outline.Select(s => s.Path).ToList();

        return new ModelDiff(
            from.ModelVersion, from.BaseCommit, to.ModelVersion, to.BaseCommit,
            added,
            Sorted(before.Where(e => !after.ContainsKey(e.Key)).Select(e => e.Value.Ref)),
            changed,
            ClaimsOnlyIn(newClaims, oldClaims),
            ClaimsOnlyIn(oldClaims, newClaims),
            [.. kept.Where(c => oldClaims[c.Key].Statement != c.Statement)
                .Select(c => new ClaimRestatement(c.Key, oldClaims[c.Key].Statement, c.Statement, oldClaims[c.Key].Status))],
            [.. kept.Select(c => (Old: oldClaims[c.Key], New: c))
                .Where(p => p.Old.Statement == p.New.Statement && (p.Old.Tier != p.New.Tier || p.Old.Confidence != p.New.Confidence))
                .Select(p => new ClaimRegrade(p.New.Key, p.New.Statement, p.Old.Tier, p.New.Tier, p.Old.Confidence, p.New.Confidence))],
            [.. added.Where(e => e.Kind == "decision" && unrecorded.Contains(e.Id))],
            [.. changed.Where(c => c.Kind == "decision" && c.Fields.Any(f => f is { Field: "rationale", Before: ModelDecision.Unrecorded }))],
            gaps ? [.. to.Coverage!.NotAnalyzed.Except(from.Coverage!.NotAnalyzed)] : null,
            gaps ? [.. from.Coverage!.NotAnalyzed.Except(to.Coverage!.NotAnalyzed)] : null,
            [.. newPaths.Except(oldPaths, StringComparer.Ordinal)],
            [.. oldPaths.Except(newPaths, StringComparer.Ordinal)]);
    }

    private sealed record Element(ElementRef Ref, IReadOnlyList<(string Name, string Value)> Fields);

    /// <summary>Every element with the reader-facing fields a change is judged by. The claims behind
    /// an element are left out: a changed citation shows up among the claims. A component is named
    /// as <paramref name="model"/> names it, or as <paramref name="other"/> does when only that
    /// version has it.</summary>
    private static Dictionary<(string Kind, string Id), Element> Elements(ProjectModel model, ProjectModel other)
    {
        var names = model.Components.Concat(other.Components).DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        string Name(string id) => names.GetValueOrDefault(id, id);
        // By id, so a renamed component is one change and not one for everything that applies to it.
        string AppliesTo(IEnumerable<string> ids) => string.Join(", ", ids.Order(StringComparer.Ordinal));

        var elements = new Dictionary<(string, string), Element>();
        void Add(string kind, string id, string label, params (string, string)[] fields) =>
            elements.TryAdd((kind, id), new Element(new ElementRef(kind, id, label), fields));

        foreach (var c in model.Components)
        {
            Add("component", c.Id, c.Name, ("name", c.Name), ("kind", c.Kind), ("responsibility", c.Responsibility ?? ""));
        }

        foreach (var r in model.Relations)
        {
            Add("relation", $"{r.From}->{r.To}:{r.Kind}", $"{Name(r.From)} → {Name(r.To)} ({r.Kind})");
        }

        foreach (var p in model.Patterns)
        {
            Add("pattern", p.Id, p.Name, ("name", p.Name), ("applies to", AppliesTo(p.AppliesTo)));
        }

        foreach (var d in model.Decisions)
        {
            Add("decision", d.Id, d.Summary, ("summary", d.Summary), ("alternatives", string.Join("; ", d.Alternatives)), ("rationale", d.Rationale));
        }

        foreach (var i in model.Intents)
        {
            Add("intent", i.Id, i.Statement, ("statement", i.Statement), ("source", i.Source.ToString()));
        }

        foreach (var f in model.Flows)
        {
            Add("flow", f.Id, f.Name, ("name", f.Name), ("steps", f.Steps.Count.ToString(CultureInfo.InvariantCulture)));
        }

        foreach (var v in model.Invariants)
        {
            Add("invariant", v.Id, v.Statement, ("statement", v.Statement), ("kind", v.Kind), ("applies to", AppliesTo(v.AppliesTo)));
        }

        return elements;
    }

    private static List<FieldChange> Changes(IReadOnlyList<(string Name, string Value)> before, IReadOnlyList<(string Name, string Value)> after) =>
        [.. before.Zip(after).Where(p => p.First.Value != p.Second.Value).Select(p => new FieldChange(p.First.Name, p.First.Value, p.Second.Value))];

    private static List<ClaimRef> ClaimsOnlyIn(Dictionary<string, ModelClaim> claims, Dictionary<string, ModelClaim> others) =>
        [.. claims.Values.Where(c => !others.ContainsKey(c.Key)).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new ClaimRef(c.Key, c.Tier, c.Statement))];

    private static List<ElementRef> Sorted(IEnumerable<ElementRef> elements) =>
        [.. elements.OrderBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Label, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)];
}
