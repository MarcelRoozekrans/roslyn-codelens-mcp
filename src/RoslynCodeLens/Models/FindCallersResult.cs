namespace RoslynCodeLens.Models;

/// <summary>
/// The call sites of a method, and whether the requested name resolved to a method at all: a name that matches
/// nothing must not read as a method without callers.
/// </summary>
/// <param name="Found">Whether the requested name resolved to at least one method or constructor.</param>
/// <param name="Callers">The call sites; empty when <paramref name="Found"/> is false.</param>
public record FindCallersResult(bool Found, IReadOnlyList<CallerInfo> Callers)
{
    public static FindCallersResult NotFound { get; } = new(false, []);
}
