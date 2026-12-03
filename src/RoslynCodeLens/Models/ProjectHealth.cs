namespace RoslynCodeLens.Models;

public record ProjectHealth(
    string Project,
    ProjectHealthCounts Counts,
    ProjectHealthHotspots Hotspots,
    /// <summary>
    /// For a multi-targeted project, its target frameworks, ordinal order. The row then counts every finding the
    /// underlying tools attribute to any of them, and its hotspots keep the project name those tools report, e.g.
    /// "Core(net8.0)". Code compiled for only some of them, such as an #if block, may not be analyzed yet. Absent
    /// for a project with one target framework.
    /// </summary>
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? TargetFrameworks = null);
