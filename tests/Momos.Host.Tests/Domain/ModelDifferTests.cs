using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Domain;

public sealed class ModelDifferTests
{
    private static ProjectModel Model(int version, Action<ProjectModel>? configure = null, ModelCoverage? coverage = null)
    {
        var model = new ProjectModel { ProjectId = Guid.Empty, ModelVersion = version, BaseCommit = $"commit{version}", AnalysisRequestId = Guid.NewGuid(), Coverage = coverage };
        model.Components.Add(new ModelComponent("cmp.app", "App", "executable", "Serves", ["clm.app"]));
        model.Components.Add(new ModelComponent("cmp.lib", "Lib", "library", null, []));
        model.Relations.Add(new ModelRelation("cmp.app", "cmp.lib", "references", ["clm.app"]));
        model.Decisions.Add(new ModelDecision("dec.a", "Split the library", [], ModelDecision.Unrecorded, ["clm.app"]));
        model.Claims.Add(Claim("clm.app", "App is a web service."));
        configure?.Invoke(model);
        return model;
    }

    private static ModelClaim Claim(string key, string statement, ClaimStatus status = ClaimStatus.Proposed, ClaimConfidence confidence = ClaimConfidence.High) =>
        new() { ProjectModelId = Guid.Empty, Key = key, Tier = ClaimTier.Fact, Statement = statement, Confidence = confidence, Origin = ClaimOrigin.Synthesized, Status = status };

    private static void Replace<T>(List<T> list, Predicate<T> which, T with) => list[list.FindIndex(which)] = with;

    [Fact]
    public void IdenticalModels_HaveAnEmptyDiff()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2));

        Assert.Equal((1, "commit1", 2, "commit2"), (diff.FromVersion, diff.FromCommit, diff.ToVersion, diff.ToCommit));
        Assert.Empty(diff.AddedElements);
        Assert.Empty(diff.RemovedElements);
        Assert.Empty(diff.ChangedElements);
        Assert.Empty(diff.AddedClaims);
        Assert.Empty(diff.RemovedClaims);
        Assert.Empty(diff.RestatedClaims);
        Assert.Empty(diff.RegradedClaims);
        Assert.Empty(diff.NewUnrecordedDecisions);
    }

    [Fact]
    public void ElementsAreComparedById_AndRelationsByTheirEndsAndKind()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2, m =>
        {
            m.Components.RemoveAll(c => c.Id == "cmp.lib");
            m.Components.Add(new ModelComponent("cmp.new", "New", "library", null, []));
            Replace(m.Relations, _ => true, new ModelRelation("cmp.app", "cmp.new", "references", []));
        }));

        Assert.Equal([new ElementRef("component", "cmp.new", "New"), new ElementRef("relation", "cmp.app->cmp.new:references", "App → New (references)")], diff.AddedElements);
        // The removed relation still names the component that only the earlier version has.
        Assert.Equal([new ElementRef("component", "cmp.lib", "Lib"), new ElementRef("relation", "cmp.app->cmp.lib:references", "App → Lib (references)")], diff.RemovedElements);
    }

    [Fact]
    public void AChangedElement_ShowsItsFieldsBeforeAndAfter_ButNotAChangedCitation()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2, m =>
        {
            Replace(m.Components, c => c.Id == "cmp.app", new ModelComponent("cmp.app", "App", "executable", "Serves the API", ["clm.app"]));
            Replace(m.Components, c => c.Id == "cmp.lib", new ModelComponent("cmp.lib", "Lib", "library", null, ["clm.app"]));
        }));

        var change = Assert.Single(diff.ChangedElements);
        Assert.Equal("cmp.app", change.Id);
        Assert.Equal(new FieldChange("responsibility", "Serves", "Serves the API"), Assert.Single(change.Fields));
    }

    [Fact]
    public void RenamingAComponent_IsOneChange_NotOneForEverythingThatAppliesToIt()
    {
        static void WithPattern(ProjectModel m) => m.Patterns.Add(new ModelPattern("pat.a", "Layers", ["cmp.lib", "cmp.app"], []));

        var diff = ModelDiffer.Compare(Model(1, WithPattern), Model(2, m =>
        {
            WithPattern(m);
            Replace(m.Components, c => c.Id == "cmp.lib", new ModelComponent("cmp.lib", "Library", "library", null, []));
        }));

        Assert.Equal("cmp.lib", Assert.Single(diff.ChangedElements).Id);
    }

    [Fact]
    public void AClaimWithTheSameKeyAndNewWording_IsRestated_NotRemovedAndAdded()
    {
        var diff = ModelDiffer.Compare(
            Model(1, m => m.Claims.Single().Status = ClaimStatus.Confirmed),
            Model(2, m => { m.Claims.Clear(); m.Claims.Add(Claim("clm.app", "App hosts the API.")); m.Claims.Add(Claim("clm.b", "B")); }));

        Assert.Equal(new ClaimRestatement("clm.app", "App is a web service.", "App hosts the API.", ClaimStatus.Confirmed), Assert.Single(diff.RestatedClaims));
        Assert.Equal("clm.b", Assert.Single(diff.AddedClaims).Key);
        Assert.Empty(diff.RemovedClaims);
    }

    [Fact]
    public void AClaimWithTheSameWordingAndAnotherConfidence_IsRegraded()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2, m => { m.Claims.Clear(); m.Claims.Add(Claim("clm.app", "App is a web service.", confidence: ClaimConfidence.Low)); }));

        var regrade = Assert.Single(diff.RegradedClaims);
        Assert.Equal((ClaimConfidence.High, ClaimConfidence.Low), (regrade.ConfidenceBefore, regrade.ConfidenceAfter));
        Assert.Empty(diff.RestatedClaims);
    }

    [Fact]
    public void DecisionsThatGainedOrLackAReason_AreCalledOut()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2, m =>
        {
            Replace(m.Decisions, d => d.Id == "dec.a", new ModelDecision("dec.a", "Split the library", [], "Two hosts need it", ["clm.app"]));
            m.Decisions.Add(new ModelDecision("dec.b", "Use one database", [], ModelDecision.Unrecorded, []));
            m.Decisions.Add(new ModelDecision("dec.c", "Use a queue", [], "Work outlives a request", []));
        }));

        Assert.Equal("dec.b", Assert.Single(diff.NewUnrecordedDecisions).Id);
        Assert.Equal("dec.a", Assert.Single(diff.RationalesRecorded).Id);
        Assert.Equal(2, diff.AddedElements.Count);
    }

    [Fact]
    public void UnreadAreasAreCompared_UnlessAVersionRecordedNone()
    {
        static ModelCoverage Unread(params string[] areas) => new([], [.. areas.Select(a => new CoverageGap(a, "not read"))], [], null);

        var diff = ModelDiffer.Compare(Model(1, coverage: Unread("a", "b")), Model(2, coverage: Unread("b", "c")));
        var withoutCoverage = ModelDiffer.Compare(Model(1), Model(2, coverage: Unread("a")));

        Assert.Equal("c", Assert.Single(diff.GapsOpened!).Area);
        Assert.Equal("a", Assert.Single(diff.GapsClosed!).Area);
        Assert.Null(withoutCoverage.GapsOpened);
        Assert.Null(withoutCoverage.GapsClosed);
    }

    [Fact]
    public void ChaptersAreComparedByPath()
    {
        static Action<ProjectModel> Chapters(params string[] paths) => m => m.Outline.AddRange(paths.Select(p => new OutlineSection(p, p, p, "", [], [])));

        var diff = ModelDiffer.Compare(Model(1, Chapters("a.md", "b.md")), Model(2, Chapters("b.md", "c.md")));

        Assert.Equal("c.md", Assert.Single(diff.SectionsAdded));
        Assert.Equal("a.md", Assert.Single(diff.SectionsRemoved));
    }

    [Fact]
    public void AVersionWithARepeatedId_IsStillCompared()
    {
        var diff = ModelDiffer.Compare(Model(1), Model(2, m =>
        {
            m.Components.Add(m.Components[0]);
            m.Claims.Add(Claim("clm.app", "App is a web service."));
        }));

        Assert.Empty(diff.AddedElements);
        Assert.Empty(diff.RestatedClaims);
    }

    [Fact]
    public void TheResponse_CarriesEveryList()
    {
        var diff = new ModelDiff(1, "a", 2, "b",
            [new("k", "added", "")], [new("k", "removed", "")], [new("k", "changed", "", [new("f", "x", "y")])],
            [new("added", ClaimTier.Fact, "")], [new("removed", ClaimTier.Fact, "")],
            [new("restated", "x", "y", ClaimStatus.Disputed)], [new("regraded", "", ClaimTier.Fact, ClaimTier.History, ClaimConfidence.High, ClaimConfidence.Low)],
            [new("k", "unrecorded", "")], [new("k", "recorded", "", [])], [new("opened", "")], [new("closed", "")], ["in.md"], ["out.md"]);

        var r = ModelDiffResponse.FromDomain(diff);

        Assert.Equal(
            ["added", "removed", "changed", "f", "added", "removed", "restated", "regraded", "unrecorded", "recorded", "opened", "closed", "in.md", "out.md"],
            [r.AddedElements.Single().Id, r.RemovedElements.Single().Id, r.ChangedElements.Single().Id, r.ChangedElements.Single().Fields.Single().Field,
             r.AddedClaims.Single().Key, r.RemovedClaims.Single().Key, r.RestatedClaims.Single().Key, r.RegradedClaims.Single().Key,
             r.NewUnrecordedDecisions.Single().Id, r.RationalesRecorded.Single().Id, r.GapsOpened!.Single().Area, r.GapsClosed!.Single().Area, r.SectionsAdded.Single(), r.SectionsRemoved.Single()]);
    }
}
