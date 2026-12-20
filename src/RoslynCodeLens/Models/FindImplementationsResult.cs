namespace RoslynCodeLens.Models;

/// <summary>
/// The implementations and derived types of a type, and whether the requested name resolved to a type at all: a name
/// that matches no type must not read as a type that nothing implements.
/// </summary>
/// <param name="Found">Whether the requested name resolved to at least one type.</param>
/// <param name="Implementations">The implementing and derived types; empty when <paramref name="Found"/> is false.</param>
public record FindImplementationsResult(bool Found, IReadOnlyList<SymbolLocation> Implementations)
{
    public static FindImplementationsResult NotFound { get; } = new(false, []);
}
