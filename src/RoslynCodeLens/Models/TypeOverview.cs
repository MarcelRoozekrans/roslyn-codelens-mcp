namespace RoslynCodeLens.Models;

public record TypeOverview(
    SymbolContext? Context,
    TypeHierarchy? Hierarchy,
    IReadOnlyList<DiagnosticInfo> Diagnostics,
    SymbolOrigin? Origin = null,
    /// <summary>Set when the solution loaded degraded or its last reload failed; the overview may be incomplete.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    object? Unreliable = null);
