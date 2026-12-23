namespace RoslynCodeLens.Tools;

/// <summary>
/// The <c>unreliable</c> block a lookup's summary carries when the solution loaded degraded or a reload failed. A project with no
/// resolved references compiles against nothing, so a lookup that involves framework or package symbols misses its
/// usages there and returns an ordinary-looking, incomplete result (#768).
/// </summary>
internal static class DegradedLoadNotice
{
    private const string LookupReason =
        "The solution loaded degraded, or its last reload failed, so these results may be incomplete or out of date: a "
        + "project without resolved references misses usages that involve framework or package symbols. See "
        + "loadDiagnostics for the cause and the fix.";

    /// <summary>The block for a lookup result, or null for a solution that loaded cleanly.</summary>
    public static object? ForLookup(IReadOnlyList<string> loadDiagnostics)
        => loadDiagnostics.Count == 0 ? null : new { reason = LookupReason, loadDiagnostics };
}
