namespace RoslynCodeLens.Models;

/// <summary>
/// The references to a symbol, and whether the requested name resolved to a symbol at all: a name that matches
/// nothing must not read as a symbol without references.
/// </summary>
/// <param name="Found">Whether the requested name resolved to at least one symbol.</param>
/// <param name="References">The references; empty when <paramref name="Found"/> is false.</param>
public record FindReferencesResult(bool Found, IReadOnlyList<SymbolReference> References)
{
    public static FindReferencesResult NotFound { get; } = new(false, []);
}
