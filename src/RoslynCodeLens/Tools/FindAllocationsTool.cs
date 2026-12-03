using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindAllocationsTool
{
    [McpServerTool(Name = "find_allocations")]
    [Description(
        "Allocation audit for a hot path: lists the source sites that allocate on the managed heap in a method and, " +
        "transitively, in the source methods it calls. Kinds: object (new of a class, anonymous object, new T(), " +
        "record `with`, expression tree), array (new T[], a params array with arguments, collection expressions), " +
        "boxing (a value type converted to object or an interface, or calling a method of object/ValueType/Enum on a " +
        "struct that doesn't override it, base calls included, or a delegate from a struct's instance method), closure (a lambda that captures a local, parameter " +
        "or this; a delegate from an instance method group, a non-static local function, an extension method bound to " +
        "a receiver such as `Func<int> f = s.Ext;`, or `new D(M)`), string (concatenation, string interpolation not bound to a handler), linq and " +
        "materialize (System.Linq.Enumerable calls other than Empty and AsEnumerable, which may allocate; " +
        "ToArray/ToList/ToDictionary/ToHashSet/ToLookup), enumeratorBoxing (foreach whose GetEnumerator returns an " +
        "interface), asyncStateMachine (async methods, lambdas and local functions, whatever they return: the state " +
        "machine is boxed on the first await that doesn't complete synchronously, so they may allocate), iterator " +
        "(yield methods), rangeCopy (a[1..] on an array or string, or a Slice from compiled code other than the core " +
        "library's Span, Memory or ArraySegment). " +
        "Left out where the compiler's lowering emits no allocation: an empty params array (Array.Empty); constant " +
        "byte, sbyte or bool data assigned to a ReadOnlySpan, and other primitive or enum constants when " +
        "RuntimeHelpers.CreateSpan exists; a Span or ReadOnlySpan collection expression without spreads when the " +
        "runtime has inline arrays, or a ReadOnlySpan one of such constants, and an empty one; an empty collection " +
        "expression for an array or a read-only interface; a lambda that captures nothing, outside a static " +
        "constructor and a generic local function; a static method group from C# 11, outside a static constructor; " +
        "foreach over an array or string, or directly over a call to a non-virtual source iterator method or to a " +
        "LINQ operator returning `IEnumerable<T>` other than AsEnumerable, Cast, OfType, Concat, GroupBy and " +
        "DefaultIfEmpty, which is its own first enumerator; a value-type operand of string concatenation whose type " +
        "overrides ToString. " +
        "Sites inside a throw, a catch, an argument of a [DoesNotReturn] call, or a block that ends in a throw and " +
        "has no return, break, continue, goto or loop in it are on a throw path, within the innermost lambda or " +
        "local function, which runs where it is invoked; so is a source method whose every call is at such a site, " +
        "a local function never converted to a delegate, called at least once, whose every call other than a " +
        "direct recursive one is at such a site or directly in the cold local function that declares it, and the " +
        "body of a [DoesNotReturn] method reached as a callee, not as a root; a [DoesNotReturn] local function " +
        "follows its calls like any local function. Calls are counted within maxDepth: a method reached normally " +
        "only beyond it, and on a throw path within it, is on a throw path. " +
        "They are left out and counted in throwPathSitesOmitted unless includeThrowPaths is true. A closure or " +
        "expression tree that captures a local or parameter is not put on a throw path by its own position, " +
        "because its frame is allocated where that variable's scope begins, and neither is an async lambda's state " +
        "machine or a method group's target, which runs where its delegate is invoked; inside a source method, " +
        "not a local function, that runs only on throw paths they are, as is every lambda and local function in " +
        "it, although its delegate may run later. " +
        "Limits: compiled code (BCL, NuGet) is not entered, so allocations inside string.Format, List.Add or " +
        "ToString calls are not seen; calls and method groups are followed to their declared target, not through " +
        "interface, virtual or delegate dispatch, and function pointers are not followed; with target frameworks " +
        "that share an assembly name, a symbol is looked up in one of them and reached in the others through the " +
        "files of its type that they also compile; Dispose of a using, static constructors and compiler-generated " +
        "record members are not followed; an implicit base() call takes the accessible base constructors that need " +
        "no argument, keeps those with the highest overload resolution priority among them when the derived type's " +
        "project is C# 13 or later, and follows the parameterless one, or each of them when none is parameterless; " +
        "boxing by a type pattern such as `x is IFoo f` is not reported; an " +
        "interpolated string converted to FormattableString or IFormattable, or built by string.Format where " +
        "DefaultInterpolatedStringHandler is missing, as on netstandard2.0, also boxes its value-type holes, and " +
        "only the string is reported; foreach directly over Take, or over Skip or " +
        "SkipLast with a count of 0, is not reported, although on an iterator that was already enumerated " +
        "GetEnumerator clones it. Reported " +
        "although they may not allocate per call: a constant array the compiler caches in a static field, such as a " +
        "ReadOnlySpan of strings; foreach over an iterator property or an OrderBy; an empty collection expression " +
        "through a collection builder such as ImmutableArray. " +
        "Rules follow the Roslyn compiler's lowering; JIT optimizations such as box elision are not modeled. A site " +
        "is where the allocation is decided, not a measured count.")]
    public static FindAllocationsResult? Execute(
        MultiSolutionManager manager,
        [Description("Method or property to audit (e.g. 'LruCache.Get' or 'MyNamespace.LruCache.Get'); every overload " +
                     "and target framework. Omit to use scope and/or hotPathAttribute.")]
        string? symbol = null,
        [Description("Roots by location instead of symbol: a namespace or type pattern ('Demo.Cache' exact, " +
                     "'Demo.Cache.*' with everything under it, '*' everything), or a file glob containing '/' or " +
                     "ending in '.cs' ('src/Cache/**/*.cs'), matched against the path relative to the solution folder.")]
        string? scope = null,
        [Description("Roots are the members marked with this attribute, or a subclass of it ('HotPath', " +
                     "'HotPathAttribute' or 'My.HotPathAttribute'). An attribute on a property marks its accessors. " +
                     "Combines with scope.")]
        string? hotPathAttribute = null,
        [Description("Follow calls into source methods. Default true.")]
        bool transitive = true,
        [Description("Max call depth from a root. Default 5.")]
        int maxDepth = 5,
        [Description("Also report sites on throw paths, marked inThrowPath. Default false.")]
        bool includeThrowPaths = false,
        [Description("Cap on methods analyzed; sets truncated when hit. Default 500.")]
        int maxMethods = 500,
        [Description(SolutionArgument.Description)] string? solution = null,
        CancellationToken cancellationToken = default)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return FindAllocationsLogic.Execute(
            context.Loaded,
            context.Resolver,
            new FindAllocationsOptions(symbol, scope, hotPathAttribute, transitive, maxDepth, includeThrowPaths, maxMethods),
            cancellationToken);
    }
}
