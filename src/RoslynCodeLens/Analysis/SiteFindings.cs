using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The findings of a scan, each place in a file reported as one compilation judges it. A file with <c>#if</c> is scanned
/// once per compilation (<see cref="SolutionScanner.EnumerateTrees"/>), and the code its copies share can get another
/// verdict in each: a value one target framework disposes of can leak in another. The compilation with the most severe
/// finding at a place speaks for it, then the one with the most findings there, then the first.
/// </summary>
/// <param name="severity">The severity of a finding as a number, the most severe lowest.</param>
internal sealed class SiteFindings<T>(Func<T, int> severity)
{
    private readonly Dictionary<(string Identity, int Start), List<(ProjectId Project, List<T> Findings)>> _sites = [];

    /// <param name="scan">The copy of the file the finding is in.</param>
    /// <param name="position">
    /// The place: the start of what the finding is about, never its span, because an <c>#if</c> inside a statement can
    /// make it end elsewhere.
    /// </param>
    /// <param name="finding">The finding.</param>
    public void Add(ScanTree scan, int position, T finding)
    {
        var key = (scan.Identity, position);
        if (!_sites.TryGetValue(key, out var verdicts))
            _sites[key] = verdicts = [];

        // The scan is done with one compilation's copy before it starts on the next.
        if (verdicts.Count == 0 || verdicts[^1].Project != scan.ProjectId)
            verdicts.Add((scan.ProjectId, []));
        verdicts[^1].Findings.Add(finding);
    }

    /// <summary>What to report. One compilation can have several findings at one place, and all of them stay.</summary>
    public List<T> ToList()
        => _sites.Values
            .SelectMany(verdicts => verdicts
                .OrderBy(v => v.Findings.Min(severity))
                .ThenByDescending(v => v.Findings.Count)
                .First().Findings)
            .ToList();
}
