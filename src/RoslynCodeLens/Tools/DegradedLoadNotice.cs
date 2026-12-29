using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

/// <summary>
/// The <c>unreliable</c> block a lookup's answer carries when the solution loaded degraded or a reload failed. A project with no
/// resolved references compiles against nothing, so a lookup that involves framework or package symbols misses them
/// there and returns an ordinary-looking, incomplete result (#768, #834).
/// </summary>
internal static class DegradedLoadNotice
{
    private const string LookupReason =
        "The solution loaded degraded, or its last reload failed, so these results may be incomplete or out of date: a "
        + "project without resolved references misses framework or package symbols and the usages that involve them. See "
        + "loadDiagnostics for the cause and the fix.";

    /// <summary>The block for a lookup result, or null for a solution that loaded cleanly.</summary>
    public static object? ForLookup(IReadOnlyList<string> loadDiagnostics)
        => loadDiagnostics.Count == 0 ? null : new { reason = LookupReason, loadDiagnostics };

    /// <summary>The error for a name that resolves to nothing, with the block in its details when the load is degraded.</summary>
    public static McpToolException SymbolNotFound(string symbol, IReadOnlyList<string> loadDiagnostics)
        => new(
            ToolErrorCode.SymbolNotFound, $"Symbol '{symbol}' not found.",
            ForLookup(loadDiagnostics) is { } unreliable ? new { symbol, unreliable } : new { symbol });
}
