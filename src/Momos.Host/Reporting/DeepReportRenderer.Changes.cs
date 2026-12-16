using System.Text;
using Momos.Host.Domain;

namespace Momos.Host.Reporting;

public static partial class DeepReportRenderer
{
    // In a folder of its own: a chapter may be called changes.md, but never has a folder in its path.
    private const string ChangesPage = "changes/index.md";

    private static string ChangesLink(ProjectModel? previous) => previous is null
        ? $"[First version of the model]({ChangesPage})"
        : $"[Changes since version {previous.ModelVersion}]({ChangesPage})";

    /// <summary>What changed since the previous model version. Everything on it is a fact about the
    /// two versions, not about the repository: it repeats their text and adds no statement.</summary>
    private static ReportDocument ChangesDocument(ProjectModel model, Tree tree, ModelDiff? diff)
    {
        var l = Links.From(DirOf(ChangesPage), "", "index.md", UnknownsPage);
        var md = new StringBuilder().Line("# What changed").Line();
        if (diff is null)
        {
            md.Line($"This is the first version of the model; there is nothing to compare it with. Back to the [summary]({l.Summary}).");
            return new(ChangesPage, md.ToString());
        }

        md.Line($"From version {diff.FromVersion} at commit {Code(diff.FromCommit)} to version {diff.ToVersion} at commit {Code(diff.ToCommit)}. Back to the [summary]({l.Summary}).").Line();
        if (model.Claims.Any(c => c.Origin == ClaimOrigin.Synthesized))
        {
            md.Line("Claims written by a language model may be worded differently from one analysis to the next. A claim that only changed its wording is listed under *Rewritten claims*, and an earlier verdict on it starts over.").Line();
        }

        Section(md, "New decisions without a recorded reason", diff.NewUnrecordedDecisions, e => Inline(e.Label));
        Section(md, "Reasons now recorded", diff.RationalesRecorded, c => $"{Inline(c.Label)} — {Inline(c.Fields.Single(f => f.Field == "rationale").After)}");
        Section(md, "Added elements", diff.AddedElements, e => Labelled(e, tree, l));
        Section(md, "Removed elements", diff.RemovedElements, e => Labelled(e, tree, l));
        Section(md, "Changed elements", diff.ChangedElements, c =>
            $"{Labelled(new ElementRef(c.Kind, c.Id, c.Label), tree, l)}: {string.Join("; ", c.Fields.Select(f => $"{f.Field} from {Quoted(f.Before)} to {Quoted(f.After)}"))}");
        Section(md, "Rewritten claims", diff.RestatedClaims, c =>
            $"{tree.ClaimLink(c.Key, l.Claims)}: {Quoted(c.Before)} is now {Quoted(c.After)}{(c.EarlierStatus == ClaimStatus.Proposed ? "" : $" (the earlier wording was {c.EarlierStatus})")}");
        Section(md, "Regraded claims", diff.RegradedClaims, c =>
            $"{Inline(c.Statement)} — {c.TierBefore}, {c.ConfidenceBefore} to {c.TierAfter}, {c.ConfidenceAfter} ({tree.ClaimLink(c.Key, l.Claims)})");
        Section(md, "New claims", diff.AddedClaims, c => $"{Inline(c.Statement)} ({tree.ClaimLink(c.Key, l.Claims)})");
        Section(md, "Claims no longer made", diff.RemovedClaims, c => $"{Inline(c.Statement)} ({Code(c.Key)})");

        if (diff.GapsOpened is null || diff.GapsClosed is null)
        {
            md.Line("## Areas not analyzed").Line().Line("One of the two versions recorded no coverage, so what was left unread cannot be compared.").Line();
        }
        else
        {
            Section(md, "Areas no longer analyzed", diff.GapsOpened, g => $"**{Inline(g.Area)}** — {Inline(g.Reason)}");
            Section(md, "Areas no longer left out", diff.GapsClosed, g => $"**{Inline(g.Area)}** — {Inline(g.Reason)}");
        }

        var titles = model.Outline.DistinctBy(s => s.Path).ToDictionary(s => s.Path, s => s.Title, StringComparer.Ordinal);
        Section(md, "Chapters added", diff.SectionsAdded, p => $"[{LinkText(titles[p])}]({Relative(DirOf(ChangesPage), p)})");
        Section(md, "Chapters removed", diff.SectionsRemoved, Code);
        return new(ChangesPage, md.ToString());
    }

    // An empty section is kept: that nothing of a kind changed is part of the answer.
    private static void Section<T>(StringBuilder md, string title, IReadOnlyList<T> items, Func<T, string> line)
    {
        md.Line($"## {title}").Line();
        if (items.Count == 0)
        {
            md.Line("None.");
        }

        foreach (var item in items)
        {
            md.Line($"- {line(item)}");
        }

        md.Line();
    }

    private static string Labelled(ElementRef e, Tree tree, Links l) =>
        $"{e.Kind} {(e.Kind == "component" && tree.HasComponent(e.Id) ? tree.ComponentLink(e.Id, l.Components) : $"**{Inline(e.Label)}**")}";

    private static string Quoted(string text) => text.Length == 0 ? "nothing" : $"“{Inline(text)}”";
}
