using Microsoft.CodeAnalysis.CodeActions;

namespace RoslynCodeLens;

/// <summary>
/// Finds the action that a title names among the actions of a position. An action can be a group, which only holds other
/// actions and cannot be applied itself.
/// </summary>
internal static class CodeActionFinder
{
    /// <summary>Between the title of a group and that of an action in it.</summary>
    private const string PathSeparator = " > ";

    /// <param name="Path">The titles of the groups around the action and its own, which tells apart actions with one title.</param>
    private sealed record Entry(CodeAction Action, string Path, bool IsNested);

    public static bool IsGroup(CodeAction action) => !action.NestedActions.IsDefaultOrEmpty;

    /// <summary>
    /// Whether the action asks for its options in a dialog of the IDE, as do all actions of a group. There is none here, so
    /// it fails on every attempt.
    /// </summary>
    public static bool NeedsDialog(CodeAction action)
        => action is CodeActionWithOptions || (IsGroup(action) && action.NestedActions.All(NeedsDialog));

    /// <summary>The action to apply, or null and the reason.</summary>
    public static (CodeAction? Action, string? Error) Find(IEnumerable<CodeAction> actions, string title)
    {
        var entries = actions.SelectMany(a => Flatten(a, groupPath: null)).ToList();
        var applicable = entries.Where(e => !NeedsDialog(e.Action)).ToList();

        // A nested action has to be named by a part of its title at least: its title can be as short as "into new overload",
        // which a longer text about another action can contain.
        var matches = FirstMatches(
            entries.Where(e => IsNamed(e, title, StringComparison.Ordinal)),
            entries.Where(e => IsNamed(e, title, StringComparison.OrdinalIgnoreCase)),
            applicable.Where(e => e.Action.Title.Contains(title, StringComparison.OrdinalIgnoreCase)),
            applicable.Where(e => !e.IsNested && title.Contains(e.Action.Title, StringComparison.OrdinalIgnoreCase)),
            entries.Where(e => e.Action.Title.Contains(title, StringComparison.OrdinalIgnoreCase)));

        if (matches.Count == 0)
            return (null, $"No action found matching title '{title}'");

        if (matches.Count > 1)
        {
            return (null, $"'{title}' matches {matches.Count} actions: {Describe(matches)}. " +
                "Pass one of these, with the title of its group, as the title.");
        }

        var match = matches[0];
        if (NeedsDialog(match.Action))
            return (null, DialogError(match.Action));
        if (IsGroup(match.Action))
        {
            var nested = applicable.Where(e => !IsGroup(e.Action) && e.Path.StartsWith(match.Path + PathSeparator, StringComparison.Ordinal));
            return (null, $"'{match.Action.Title}' is a group of actions and cannot be applied itself. Pass the title of one of its actions: {Describe(nested)}.");
        }

        return (match.Action, null);
    }

    private static IEnumerable<Entry> Flatten(CodeAction action, string? groupPath)
    {
        var path = groupPath is null ? action.Title : groupPath + PathSeparator + action.Title;
        var nested = IsGroup(action) ? action.NestedActions.SelectMany(a => Flatten(a, path)) : [];
        return nested.Prepend(new Entry(action, path, groupPath is not null));
    }

    // By its own title, or with the title of its group, and of the groups around that one, in front.
    private static bool IsNamed(Entry entry, string title, StringComparison comparison)
        => string.Equals(entry.Action.Title, title, comparison)
            || string.Equals(entry.Path, title, comparison)
            || (title.Contains(PathSeparator, StringComparison.Ordinal) && entry.Path.EndsWith(PathSeparator + title, comparison));

    /// <summary>
    /// The matches of the first rule that has any. An action outside a group comes before one in a group, and the first
    /// one counts: providers offer the same action more than once.
    /// </summary>
    private static List<Entry> FirstMatches(params IEnumerable<Entry>[] rules)
    {
        foreach (var rule in rules)
        {
            var matches = rule.DistinctBy(e => e.Path, StringComparer.Ordinal).ToList();
            if (matches.Find(e => !e.IsNested) is { } topLevel)
                return [topLevel];
            if (matches.Count > 0)
                return matches;
        }

        return [];
    }

    private static string Describe(IEnumerable<Entry> entries)
        => string.Join(", ", entries.Select(e => $"'{e.Path}'").Distinct(StringComparer.Ordinal));

    private static string DialogError(CodeAction action)
    {
        var error = $"'{action.Title}' asks for its options in a dialog of the IDE, so it cannot be applied here.";
        return action.GetType().Name.StartsWith("ChangeSignature", StringComparison.Ordinal)
            ? error + " Use the change_signature tool instead."
            : error;
    }
}
