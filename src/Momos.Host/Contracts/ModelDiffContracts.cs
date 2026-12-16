using Momos.Host.Domain;

namespace Momos.Host.Contracts;

public sealed record FieldChangeDto(string Field, string Before, string After);

public sealed record ElementRefDto(string Kind, string Id, string Label);

public sealed record ElementChangeDto(string Kind, string Id, string Label, IReadOnlyList<FieldChangeDto> Fields);

public sealed record ClaimRefDto(string Key, ClaimTier Tier, string Statement);

public sealed record ClaimRestatementDto(string Key, string Before, string After, ClaimStatus EarlierStatus);

public sealed record ClaimRegradeDto(string Key, string Statement, ClaimTier TierBefore, ClaimTier TierAfter, ClaimConfidence ConfidenceBefore, ClaimConfidence ConfidenceAfter);

public sealed record ModelDiffResponse(
    int FromVersion, string FromCommit, int ToVersion, string ToCommit,
    IReadOnlyList<ElementRefDto> AddedElements, IReadOnlyList<ElementRefDto> RemovedElements, IReadOnlyList<ElementChangeDto> ChangedElements,
    IReadOnlyList<ClaimRefDto> AddedClaims, IReadOnlyList<ClaimRefDto> RemovedClaims,
    IReadOnlyList<ClaimRestatementDto> RestatedClaims, IReadOnlyList<ClaimRegradeDto> RegradedClaims,
    IReadOnlyList<ElementRefDto> NewUnrecordedDecisions, IReadOnlyList<ElementChangeDto> RationalesRecorded,
    IReadOnlyList<CoverageGapDto>? GapsOpened, IReadOnlyList<CoverageGapDto>? GapsClosed,
    IReadOnlyList<string> SectionsAdded, IReadOnlyList<string> SectionsRemoved)
{
    public static ModelDiffResponse FromDomain(ModelDiff d) => new(
        d.FromVersion, d.FromCommit, d.ToVersion, d.ToCommit,
        Refs(d.AddedElements), Refs(d.RemovedElements), Changes(d.ChangedElements),
        Claims(d.AddedClaims), Claims(d.RemovedClaims),
        [.. d.RestatedClaims.Select(c => new ClaimRestatementDto(c.Key, c.Before, c.After, c.EarlierStatus))],
        [.. d.RegradedClaims.Select(c => new ClaimRegradeDto(c.Key, c.Statement, c.TierBefore, c.TierAfter, c.ConfidenceBefore, c.ConfidenceAfter))],
        Refs(d.NewUnrecordedDecisions), Changes(d.RationalesRecorded),
        Gaps(d.GapsOpened), Gaps(d.GapsClosed),
        d.SectionsAdded, d.SectionsRemoved);

    private static List<ElementRefDto> Refs(IEnumerable<ElementRef> elements) => [.. elements.Select(e => new ElementRefDto(e.Kind, e.Id, e.Label))];

    private static List<ElementChangeDto> Changes(IEnumerable<ElementChange> changes) =>
        [.. changes.Select(c => new ElementChangeDto(c.Kind, c.Id, c.Label, [.. c.Fields.Select(f => new FieldChangeDto(f.Field, f.Before, f.After))]))];

    private static List<ClaimRefDto> Claims(IEnumerable<ClaimRef> claims) => [.. claims.Select(c => new ClaimRefDto(c.Key, c.Tier, c.Statement))];

    private static List<CoverageGapDto>? Gaps(IEnumerable<CoverageGap>? gaps) => gaps is null ? null : [.. gaps.Select(g => new CoverageGapDto(g.Area, g.Reason))];
}
