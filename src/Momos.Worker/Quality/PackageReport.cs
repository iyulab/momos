using System.Text.Json;

namespace Momos.Worker.Quality;

/// <summary>What <c>dotnet list package --format json</c> says of the packages it was asked to find.</summary>
internal sealed record PackageReport(IReadOnlyList<string> Sources, IReadOnlyList<PackageReport.Entry> Entries)
{
    internal sealed record Entry(string Project, string Id, string Version, bool Transitive, IReadOnlyList<Advisory> Advisories, IReadOnlyList<string> DeprecationReasons, string? Alternative);

    internal sealed record Advisory(string Severity, string Url);

    /// <summary>Null when the text is not a whole report, or says itself that something kept it from one.</summary>
    public static PackageReport? Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            if (Items(root, "problems").Any() || !root.TryGetProperty("projects", out _))
            {
                return null;
            }

            return new PackageReport(
                [.. Items(root, "sources").Select(s => s.GetString() ?? "")],
                [
                    .. from project in Items(root, "projects")
                       from framework in Items(project, "frameworks")
                       from list in new[] { "topLevelPackages", "transitivePackages" }
                       from package in Items(framework, list)
                       select Read(project.GetProperty("path").GetString() ?? "", package, list == "transitivePackages"),
                ]);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static Entry Read(string project, JsonElement package, bool transitive) => new(
        project,
        package.GetProperty("id").GetString() ?? "",
        package.GetProperty("resolvedVersion").GetString() ?? "",
        transitive,
        [.. Items(package, "vulnerabilities").Select(v => new Advisory(v.GetProperty("severity").GetString() ?? "", v.GetProperty("advisoryurl").GetString() ?? ""))],
        [.. Items(package, "deprecationReasons").Select(r => r.GetString() ?? "")],
        package.TryGetProperty("alternativePackage", out var other) ? other.GetProperty("id").GetString() : null);

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var items) ? items.EnumerateArray() : [];
}
