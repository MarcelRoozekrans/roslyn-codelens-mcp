namespace RoslynCodeLens.Models;

public record SymbolContext(
    string FullName,
    string Namespace,
    string Project,
    string File,
    int Line,
    string? BaseClass,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<string> InjectedDependencies,
    IReadOnlyList<string> PublicMembers,
    SymbolOrigin? Origin = null,
    /// <summary>Set when the solution loaded degraded or its last reload failed; the context may be incomplete.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    object? Unreliable = null);
