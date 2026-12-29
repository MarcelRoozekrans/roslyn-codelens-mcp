namespace RoslynCodeLens.Models;

public record TypeHierarchy(
    IReadOnlyList<SymbolLocation> Bases,
    IReadOnlyList<SymbolLocation> Interfaces,
    IReadOnlyList<SymbolLocation> Derived,
    SymbolOrigin? Origin = null,
    /// <summary>Set when the solution loaded degraded or its last reload failed; the hierarchy may be incomplete.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    object? Unreliable = null);
