namespace RoslynCodeLens.Models;

/// <summary>
/// The patterns of one rule that matched no scope. <see cref="From"/> holds the rule's <c>from</c> pattern when that
/// matched nothing, and is otherwise empty; <see cref="To"/> holds each <c>to</c> pattern that matched nothing.
/// </summary>
/// <remarks>
/// A rule with an unmatched pattern still runs: a rule for a namespace that does not exist yet is legitimate. The
/// report is there because a misspelled pattern otherwise passes exactly like a boundary that holds.
/// </remarks>
public record UnmatchedRulePatterns(int RuleIndex, IReadOnlyList<string> From, IReadOnlyList<string> To);

/// <summary>
/// What <c>check_architecture</c> found: the violated edges, and per rule the patterns that matched no scope.
/// </summary>
public record ArchitectureCheckResult(
    IReadOnlyList<ArchitectureViolation> Violations,
    IReadOnlyList<UnmatchedRulePatterns> UnmatchedPatterns);
