namespace RoslynCodeLens.Models;

/// <summary>
/// The implementations and derived types of a type, or the implementations and overrides of a member, and whether the
/// requested name resolved at all: a name that matches nothing must not read as a symbol that nothing implements.
/// </summary>
/// <param name="Found">Whether the requested name resolved to at least one type or member.</param>
/// <param name="Implementations">
/// The implementing and derived types, or the implementing and overriding members; empty when <paramref name="Found"/> is
/// false.
/// </param>
/// <param name="IsMember">Whether the name resolved to a member and not to a type.</param>
public record FindImplementationsResult(
    bool Found, IReadOnlyList<SymbolLocation> Implementations, bool IsMember = false)
{
    public static FindImplementationsResult NotFound { get; } = new(false, []);
}
