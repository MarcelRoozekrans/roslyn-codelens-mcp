using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static class FindTestsForSymbolLogic
{
    public static FindTestsForSymbolResult Execute(
        LoadedSolution loaded,
        SymbolResolver source,
        string symbol,
        bool transitive = false,
        int maxDepth = 3)
    {
        maxDepth = Math.Clamp(maxDepth, 1, 5);

        var targetMethods = ResolveTargets(source, symbol);
        if (targetMethods.Count == 0)
            return new FindTestsForSymbolResult(symbol, [], []);

        var testProjectIds = TestProjectDetector.GetTestProjectIds(loaded.Solution);
        if (testProjectIds.IsEmpty)
            return new FindTestsForSymbolResult(symbol, [], []);

        var directTests = new List<TestReference>();
        var transitiveTests = new List<TestReference>();
        var targetName = symbol[(symbol.LastIndexOf('.') + 1)..];
        BfsWalk(loaded, source, targetMethods, targetName, transitive, maxDepth, directTests, transitiveTests);

        return new FindTestsForSymbolResult(symbol, directTests, transitiveTests);
    }

    /// <summary>
    /// The methods <paramref name="symbol"/> names. FindMethods matches members by name, and an explicit interface
    /// implementation is named after its interface member ("IStore.Put"), so those of the named type are added here.
    /// </summary>
    private static List<IMethodSymbol> ResolveTargets(SymbolResolver source, string symbol)
    {
        var targets = new List<IMethodSymbol>(source.FindMethods(symbol));
        var dot = symbol.LastIndexOf('.');
        if (dot < 0)
            return targets;

        var methodName = symbol[(dot + 1)..];
        foreach (var type in source.FindNamedTypes(symbol[..dot]))
        {
            foreach (var member in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (member.ExplicitInterfaceImplementations.Any(i => string.Equals(i.Name, methodName, StringComparison.Ordinal)))
                    targets.Add(member);
            }
        }

        return targets;
    }

    private static void BfsWalk(
        LoadedSolution loaded,
        SymbolResolver source,
        IReadOnlyList<IMethodSymbol> targetMethods,
        string targetName,
        bool transitive,
        int maxDepth,
        List<TestReference> directTests,
        List<TestReference> transitiveTests)
    {
        // Report each test once, even when it exists as one instance per target framework...
        var seenTestSymbols = new HashSet<IMethodSymbol>(source.SymbolComparer);
        // ...but classify every instance: a test attribute may exist on one target framework only.
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        // BFS: each entry is (methods we want callers for, chain so far ending with the target method's short name,
        // whether the chain passes through a dispatched call). The targets share one entry and so one scan, which
        // reports a test that calls one target directly and another one through an interface as a direct caller.
        var queue = new Queue<(IReadOnlyList<IMethodSymbol> Methods, List<string> Chain, int Depth, bool ViaDispatch)>();
        queue.Enqueue((targetMethods, [targetName], 0, false));
        foreach (var t in targetMethods)
            visited.Add(t);

        while (queue.Count > 0)
        {
            var (frontier, chain, depth, chainViaDispatch) = queue.Dequeue();

            foreach (var caller in EnumerateDirectCallers(loaded, source, frontier))
            {
                if (!visited.Add(caller.Method))
                    continue;

                var viaDispatch = chainViaDispatch || caller.ViaDispatch;
                var classification = ClassifyAsTest(caller.Method, caller.ProjectName);
                if (classification is not null)
                {
                    if (!seenTestSymbols.Add(caller.Method))
                        continue;

                    if (depth == 0)
                    {
                        // Direct hit
                        directTests.Add(classification with { ViaDispatch = viaDispatch });
                    }
                    else if (transitive)
                    {
                        // Transitive hit — attach call chain (caller's path through helpers to target)
                        transitiveTests.Add(classification with { CallChain = chain, ViaDispatch = viaDispatch });
                    }
                    // Tests are terminal — never expand past them.
                    continue;
                }

                // Non-test caller. In transitive mode, enqueue if depth budget remains.
                if (transitive && depth + 1 < maxDepth)
                {
                    var newChain = new List<string>(chain.Count + 1) { caller.Method.Name };
                    newChain.AddRange(chain);
                    queue.Enqueue(([caller.Method], newChain, depth + 1, viaDispatch));
                }
            }
        }
    }

    /// <summary>A method that calls a frontier method. ViaDispatch is set when none of its calls binds to one directly.</summary>
    private record DirectCaller(IMethodSymbol Method, string ProjectName, bool ViaDispatch);

    private static List<DirectCaller> EnumerateDirectCallers(
        LoadedSolution loaded,
        SymbolResolver source,
        IReadOnlyList<IMethodSymbol> targets)
    {
        var direct = new HashSet<ISymbol>(source.SymbolComparer);
        foreach (var target in targets)
        {
            direct.Add(target);
            direct.Add(target.OriginalDefinition);
        }

        var dispatch = CollectDispatchMembers(source, targets);

        // Two-pass scan: test projects (terminal lookups) and non-test projects
        // (helper hops in transitive mode). We need both because a helper might live
        // in TestLib2 (non-test project) and a test in NUnitFixture invokes it.
        var callers = new List<DirectCaller>();
        var callerIndex = new Dictionary<IMethodSymbol, int>(SymbolEqualityComparer.Default);
        foreach (var (projectId, compilation) in loaded.Compilations)
        {
            var projectName = source.GetProjectName(projectId);

            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                var semanticModel = compilation.GetSemanticModel(syntaxTree);
                var root = syntaxTree.GetRoot();

                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                    if (symbolInfo.Symbol is not IMethodSymbol calledMethod)
                        continue;

                    var viaDispatch = !direct.Contains(calledMethod) && !direct.Contains(calledMethod.OriginalDefinition);

                    // A base call is not dispatched: base.M() runs the base member and never an override of it.
                    if (viaDispatch && (IsBaseCall(invocation) || !dispatch.Contains(calledMethod.OriginalDefinition)))
                        continue;

                    var enclosing = FindEnclosingMethodSymbol(invocation, semanticModel);
                    if (enclosing is null)
                        continue;

                    // One entry per caller: a single call that binds to a target directly makes the caller direct.
                    if (callerIndex.TryGetValue(enclosing, out var index))
                    {
                        callers[index] = callers[index] with { ViaDispatch = callers[index].ViaDispatch && viaDispatch };
                        continue;
                    }

                    callerIndex[enclosing] = callers.Count;
                    callers.Add(new DirectCaller(enclosing, projectName, viaDispatch));
                }
            }
        }

        return callers;
    }

    /// <summary>
    /// The members a call can bind to and still run one of <paramref name="methods"/>, depending on the runtime type:
    /// the members each method overrides, along the whole override chain, and the interface members it implements.
    /// A method can implement an interface that only a derived type declares, so the derived types are asked too.
    /// Original definitions are kept, because a call through IRepository&lt;string&gt; binds to a constructed member.
    /// </summary>
    private static HashSet<ISymbol> CollectDispatchMembers(SymbolResolver source, IReadOnlyList<IMethodSymbol> methods)
    {
        var comparer = source.SymbolComparer;
        var dispatch = new HashSet<ISymbol>(comparer);

        foreach (var method in methods)
        {
            // The method and the members it overrides: an interface member implemented by any of them reaches the method.
            var hierarchy = new HashSet<ISymbol>(comparer) { method.OriginalDefinition };
            for (var overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
            {
                hierarchy.Add(overridden.OriginalDefinition);
                dispatch.Add(overridden.OriginalDefinition);
            }

            foreach (var type in source.GetDerivedTypes(method.ContainingType).Prepend(method.ContainingType))
            {
                foreach (var iface in type.AllInterfaces)
                {
                    foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                    {
                        // Null for interface members nothing implements, such as static members.
                        if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                            && hierarchy.Contains(implementation.OriginalDefinition))
                        {
                            dispatch.Add(member.OriginalDefinition);
                        }
                    }
                }
            }
        }

        return dispatch;
    }

    private static bool IsBaseCall(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax };

    private static IMethodSymbol? FindEnclosingMethodSymbol(SyntaxNode node, SemanticModel semanticModel)
    {
        var methodDecl = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (methodDecl is null)
            return null;
        return semanticModel.GetDeclaredSymbol(methodDecl) as IMethodSymbol;
    }

    private static TestReference? ClassifyAsTest(IMethodSymbol method, string projectName)
    {
        var classification = TestMethodClassifier.Classify(method);
        if (classification is null) return null;

        var location = method.Locations.FirstOrDefault(l => l.IsInSource);
        if (location is null) return null;

        var lineSpan = location.GetLineSpan();

        return new TestReference(
            FullyQualifiedName: method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty, StringComparison.Ordinal),
            Framework: classification.Framework,
            Attribute: classification.AttributeShortName,
            FilePath: lineSpan.Path,
            Line: lineSpan.StartLinePosition.Line + 1,
            Project: projectName);
    }
}
