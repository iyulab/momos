using System.Globalization;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

/// <summary>Tracked files at the sizes where GitHub starts to warn about a file (50 MB) and where it
/// refuses it (100 MB).</summary>
public sealed class LargeFilesAxis(IExecutionRuntimeProvider runtime) : IQualityAxis
{
    private const long MB = 1024 * 1024;
    private const long WarnedOver = 50 * MB;
    private const long RefusedOver = 100 * MB;

    // -z: without it git quotes a path with characters outside ASCII, and the quoted form names no file.
    private static readonly string[] Command = ["ls-tree", "-r", "-l", "-z", "HEAD"];

    public string Key => "repository.large-files";

    public async Task<AxisOutcome> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        var listing = await runtime.ExecuteAsync(session, new ExecutionCommand("git", Command), cancellationToken);
        if (!listing.Success)
        {
            return AxisOutcome.NotExamined("the files of the commit could not be listed");
        }

        var files = Parse(listing.Output ?? "").OrderByDescending(f => f.Size).ToList();
        var large = files.FindAll(f => f.Size > WarnedOver);
        var refused = large.FindAll(f => f.Size > RefusedOver);
        var excerpt = files.Count == 0 ? "no files" : string.Create(CultureInfo.InvariantCulture, $"{files.Count} {(files.Count == 1 ? "file" : "files")}, {Megabytes(files.Sum(f => f.Size))} in all; the largest is {Megabytes(files[0].Size)}");
        return new AxisOutcome(
            refused.Count > 0 ? ExamVerdict.Abnormal : large.Count > 0 ? ExamVerdict.Watch : ExamVerdict.Normal,
            large.Count,
            null,
            [new ExamEvidencePayload($"git {string.Join(' ', Command)}", excerpt)],
            [
                .. FollowUp("file-over-100-mb", FollowUpSeverity.Major, refused),
                .. FollowUp("file-over-50-mb", FollowUpSeverity.Minor, large.FindAll(f => f.Size <= RefusedOver)),
            ],
            [new ExamMeasurementPayload("tracked-files", files.Count.ToString(CultureInfo.InvariantCulture))]);
    }

    private IEnumerable<FollowUpPayload> FollowUp(string rule, FollowUpSeverity severity, List<(string Path, long Size)> files)
    {
        var shown = Locations.Shown(files.Select(f => new FollowUpLocationPayload(
            f.Path, Note: Megabytes(f.Size))));
        if (shown.Count > 0)
        {
            yield return new FollowUpPayload(Key, rule, severity, FollowUpGrade.Observed, null, shown, files.Count);
        }
    }

    // One entry: "<mode> <type> <object> <size>\t<path>". A submodule has "-" for its size and is no file here.
    private static IEnumerable<(string Path, long Size)> Parse(string listing)
    {
        foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            if (tab > 0 && long.TryParse(entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                yield return (entry[(tab + 1)..], size);
            }
        }
    }

    private static string Megabytes(long bytes) =>
        bytes < MB / 10 ? "under 0.1 MB" : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)MB:F1} MB");
}
