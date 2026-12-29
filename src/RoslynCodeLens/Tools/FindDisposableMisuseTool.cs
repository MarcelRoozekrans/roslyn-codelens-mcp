using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindDisposableMisuseTool
{
    [McpServerTool(Name = "find_disposable_misuse", ReadOnly = true)]
    [Description(
        "Detect IDisposable / IAsyncDisposable instances at risk of leaking. " +
        "Patterns: local variables holding a disposable the method created (by new or a " +
        "method call, also through ?:, ??, switch, ?. or await, where at least one arm creates " +
        "a value and each other arm creates one or yields null, default or throw) that " +
        "aren't wrapped in using/await using/returned/assigned-" +
        "to-field-or-out-parameter, or disposed by Dispose(), DisposeAsync(), ?.Dispose(), " +
        "using (x) or await using of x.ConfigureAwait(false), also as the only statement of an " +
        "if with no else on `x != null`, `x is not null` or `x is {}`, or of each branch of an " +
        "if with an else, on every path: " +
        "in a later statement of the same block or switch section, or " +
        "in the finally of one, with no return, throw, jump, yield or reassignment before it " +
        "(DisposableNotDisposed, warning); bare-expression-statement discards of a disposable " +
        "creator/factory (DisposableDiscarded, error); and created values passed to a " +
        "constructor whose result " +
        "is itself returned by the method, not by a lambda or query clause in it, stored in a " +
        "field, property, element or out parameter of something that outlives the method (a " +
        "local does when it may hold an object the method did not create, or holds one that " +
        "itself outlives the method, after `var b = a;` through either local; a field of a struct " +
        "local does when the local is returned, stored or disposed after the store, and a field of " +
        "a by-value struct parameter never does), disposed, or put in an " +
        "array, collection, tuple or initialized object of which that holds, before any " +
        "reassignment; `x = new BufferedStream(x)` keeps the link " +
        "(OwnershipTransferred, info: the wrapper may have been told to leave it open). " +
        "A value created and assigned to an existing local, `s = new X();` or an element of a " +
        "tuple deconstruction, is judged on its own and reported at the assignment; there a " +
        "disposal in any block counts on the paths that pass it, and `s ??= new X()` and " +
        "`(s, t) = Make()` are not judged. " +
        "A throw that a catch in the same method may take goes on in that catch, so a value " +
        "still held there and never released is reported; an exception that leaves the method, " +
        "that a call throws or that a catch with a filter may take is not followed. " +
        "A local read from a field, property, element or parameter is not reported, nor one " +
        "taken out of such a location by Interlocked.Exchange/CompareExchange, or stored into " +
        "one that outlives the method by Interlocked.Exchange, or by a CompareExchange of the " +
        "form `if (Interlocked.CompareExchange(ref _x, s, null) != null) s.Dispose();`. A lambda " +
        "or Dispose method group that disposes or returns the local releases it when the " +
        "delegate is returned or stored and the local is not written again. " +
        "Returns a summary plus a per-violation list (severity error/warning/info, location, " +
        "containing method, snippet). Skips test projects and generated code. " +
        "A discarded fluent call, one that returns its own receiver, is not reported when its " +
        "chain starts at a local, a parameter, this, a static field or property, or a field, " +
        "property, indexer or array element read, at any depth, from one of those, with a " +
        "getter or indexer trusted to return an existing value; for a " +
        "method without source that is assumed when it returns its receiver's type, so a " +
        "compiled method that returns a new instance of that type is missed. " +
        "Tasks are not reported, generic and derived ones included, since a task needs no disposing. " +
        "A value of a generic type parameter counts as disposable when one of its constraints does, " +
        "and as a task when one of them is a task. " +
        "Scope: methods only (not constructors/accessors/operators); ownership transfer " +
        "via a method argument is not detected, except to a call or user-defined conversion " +
        "whose result, or awaited result, can hold it (not void, a string, a scalar, nullable " +
        "or not, or an array of those, at any depth) and is returned or stored, a fluent call on it, one returning its " +
        "own type, included; a hand-off to a wrapper on only some " +
        "paths still counts. " +
        "Static analysis only — no fix suggestions.")]
    public static FindDisposableMisuseResult Execute(
        MultiSolutionManager manager,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        return FindDisposableMisuseLogic.Execute(
            context.Loaded,
            context.Resolver);
    }
}
