using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Finds the members a language construct binds by pattern: the GetEnumerator, MoveNext and Current
/// of a foreach, the GetAwaiter of an await, the Deconstruct of <c>var (a, b) = x</c>, and so on.
/// No identifier at the use site names them, so a walk over names alone sees them as unused.
/// </summary>
internal static class ImplicitUsageCollector
{
    /// <summary>
    /// Appends to <paramref name="found"/> every member the compiler binds implicitly at
    /// <paramref name="node"/>. Nested constructs are left to their own nodes, so a caller that
    /// visits every node of a tree collects each member once per use.
    /// </summary>
    public static void Collect(SyntaxNode node, SemanticModel model, List<ISymbol> found)
    {
        switch (node)
        {
            case CommonForEachStatementSyntax forEach:
                AddForEach(found, model, forEach);
                break;

            case AwaitExpressionSyntax awaitExpression:
                AddAwait(found, model.GetAwaitExpressionInfo(awaitExpression));
                break;

            // The parser always fills one of Declaration and Expression.
            case UsingStatementSyntax usingStatement:
                AddDispose(found, model, usingStatement.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
                    usingStatement.Declaration?.Type ?? usingStatement.Expression!);
                break;

            case LocalDeclarationStatementSyntax local when local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword):
                AddDispose(found, model, local.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword), local.Declaration.Type);
                break;

            // var (a, b) = x; and (a, b) = x;
            case AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax } assignment:
                AddDeconstruction(found, model.GetDeconstructionInfo(assignment));
                break;

            // x is Shape(3, _)
            case RecursivePatternSyntax { PositionalPatternClause: not null } pattern:
                if (model.GetOperation(pattern) is IRecursivePatternOperation recursivePattern)
                    Add(found, recursivePattern.DeconstructSymbol);
                break;

            case InitializerExpressionSyntax initializer when initializer.IsKind(SyntaxKind.CollectionInitializerExpression):
                foreach (var element in initializer.Expressions)
                    Add(found, model.GetCollectionInitializerSymbolInfo(element).Symbol);
                break;

            // from, let, join, where and orderby. The first from binds only a Cast, when it names a type.
            case QueryClauseSyntax queryClause:
                var clauseInfo = model.GetQueryClauseInfo(queryClause);
                Add(found, clauseInfo.CastInfo.Symbol);
                Add(found, clauseInfo.OperationInfo.Symbol);
                break;

            // OrderBy or ThenBy for each orderby key, Select or GroupBy, and the constructor of a
            // target-typed new(), which also counts its type as used.
            case OrderingSyntax or SelectOrGroupClauseSyntax or ImplicitObjectCreationExpressionSyntax:
                Add(found, model.GetSymbolInfo(node).Symbol);
                break;
        }
    }

    /// <summary>
    /// foreach and await foreach. For the latter the info names MoveNextAsync and DisposeAsync, and
    /// the awaiter members of what they return, which the loop awaits with no await expression.
    /// An enumerator that implements IDisposable, or IAsyncDisposable for await foreach, can be
    /// disposed through the interface, and then the info names the interface member, so its
    /// implementation on the enumerator is added too.
    /// </summary>
    private static void AddForEach(List<ISymbol> found, SemanticModel model, CommonForEachStatementSyntax forEach)
    {
        var info = model.GetForEachStatementInfo(forEach);
        Add(found, info.GetEnumeratorMethod);
        Add(found, info.MoveNextMethod);
        Add(found, info.CurrentProperty);
        Add(found, info.DisposeMethod);
        if (info.DisposeMethod is { ContainingType.TypeKind: TypeKind.Interface } interfaceDispose)
            Add(found, info.GetEnumeratorMethod?.ReturnType.FindImplementationForInterfaceMember(interfaceDispose));
        AddAwait(found, info.MoveNextAwaitableInfo);
        AddAwait(found, info.DisposeAwaitableInfo);

        // foreach (var (key, value) in entries)
        if (forEach is ForEachVariableStatementSyntax deconstructing)
            AddDeconstruction(found, model.GetDeconstructionInfo(deconstructing));
    }

    private static void Add(List<ISymbol> found, ISymbol? symbol)
    {
        if (symbol is not null)
            found.Add(symbol);
    }

    private static void AddAwait(List<ISymbol> found, AwaitExpressionInfo info)
    {
        Add(found, info.GetAwaiterMethod);
        Add(found, info.IsCompletedProperty);
        Add(found, info.GetResultMethod);
    }

    private static void AddDeconstruction(List<ISymbol> found, DeconstructionInfo info)
    {
        Add(found, info.Method);
        foreach (var nested in info.Nested)
            AddDeconstruction(found, nested);
    }

    /// <summary>
    /// Roslyn exposes no public API for the method a using statement or declaration disposes with:
    /// IUsingOperation keeps it internal. It is found the way the compiler finds it. A resource that
    /// converts to IDisposable, or IAsyncDisposable for await using, is disposed through that
    /// interface, so its implementation is the method, explicit ones included. For a Resource?
    /// it is the implementation on Resource, because Nullable itself implements no interface. Any
    /// other resource is disposed by pattern, through the accessible Dispose or DisposeAsync that
    /// a call with no arguments resolves to. await using then awaits what DisposeAsync returns,
    /// with no await expression in the source, and Roslyn keeps that awaiter internal too.
    /// </summary>
    private static void AddDispose(
        List<ISymbol> found, SemanticModel model, bool isAsync, ExpressionSyntax resource)
    {
        var type = model.GetTypeInfo(resource).Type;
        if (type is null)
            return;

        var (name, disposable) = isAsync
            ? (WellKnownMemberNames.DisposeAsyncMethodName, model.Compilation.GetTypeByMetadataName("System.IAsyncDisposable"))
            : (WellKnownMemberNames.DisposeMethodName, model.Compilation.GetSpecialType(SpecialType.System_IDisposable));

        IMethodSymbol? dispose;
        if (disposable is not null
            && model.Compilation.ClassifyConversion(type, disposable) is { IsImplicit: true, IsUserDefined: false }
            && disposable.GetMembers(name) is [IMethodSymbol interfaceMember, ..])
        {
            found.Add(interfaceMember);
            var implementing = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                ? ((INamedTypeSymbol)type).TypeArguments[0]
                : type;
            Add(found, implementing.FindImplementationForInterfaceMember(interfaceMember));
            dispose = interfaceMember;
        }
        else
        {
            dispose = ResolveCallWithoutArguments(model.LookupSymbols(resource.SpanStart, type, name));
            Add(found, dispose);
        }

        if (isAsync && dispose is not null)
            AddAwaitPattern(found, model, resource.SpanStart, dispose.ReturnType);
    }

    /// <summary>
    /// The members an await of a value of <paramref name="awaitable"/> type binds: GetAwaiter, an
    /// extension one included, then the awaiter's IsCompleted and GetResult.
    /// </summary>
    private static void AddAwaitPattern(List<ISymbol> found, SemanticModel model, int position, ITypeSymbol awaitable)
    {
        var getAwaiter = ResolveCallWithoutArguments(
            model.LookupSymbols(position, awaitable, WellKnownMemberNames.GetAwaiter, includeReducedExtensionMethods: true));
        if (getAwaiter is null)
            return;

        found.Add(getAwaiter);
        var awaiter = getAwaiter.ReturnType;
        Add(found, model.LookupSymbols(position, awaiter, WellKnownMemberNames.IsCompleted).OfType<IPropertySymbol>().FirstOrDefault());
        Add(found, ResolveCallWithoutArguments(model.LookupSymbols(position, awaiter, WellKnownMemberNames.GetResult)));
    }

    /// <summary>
    /// The method of a group that a call with no arguments binds to. A generic method cannot infer
    /// its type arguments from nothing, so it never applies, and with an instance receiver a static
    /// one does not either. Of the methods that apply, overload resolution first drops those of a
    /// base type when a more derived type declares one too, and an override counts as declared
    /// where the method it overrides is. Of the rest it prefers a method that needs no default
    /// arguments, then one that needs no params array expanded.
    /// </summary>
    private static IMethodSymbol? ResolveCallWithoutArguments(IEnumerable<ISymbol> group)
    {
        var applicable = new List<(IMethodSymbol Method, int Cost)>();
        foreach (var method in group.OfType<IMethodSymbol>())
        {
            var cost = CostWithoutArguments(method);
            if (cost != int.MaxValue)
                applicable.Add((method, cost));
        }

        IMethodSymbol? best = null;
        var bestCost = int.MaxValue;
        foreach (var (method, cost) in applicable)
        {
            if (cost < bestCost && !IsInABaseOfAnother(method, applicable))
            {
                best = method;
                bestCost = cost;
            }
        }

        return best;
    }

    /// <summary>
    /// Whether another applicable instance method is declared in a type derived from the one
    /// <paramref name="method"/> is declared in. An extension method belongs to no such type.
    /// </summary>
    private static bool IsInABaseOfAnother(IMethodSymbol method, List<(IMethodSymbol Method, int Cost)> applicable)
    {
        var declaringType = DeclaringType(method);
        foreach (var (other, _) in applicable)
        {
            if (other.MethodKind == MethodKind.ReducedExtension)
                continue;

            for (var baseType = DeclaringType(other).BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(baseType, declaringType))
                    return true;
            }
        }

        return false;
    }

    /// <summary>The type that declares the method an override overrides, at the start of the chain.</summary>
    private static INamedTypeSymbol DeclaringType(IMethodSymbol method)
    {
        while (method.OverriddenMethod is { } overridden)
            method = overridden;
        return method.ContainingType;
    }

    /// <summary>0 with no parameters, 1 with optional ones filled in, 2 with a params array, MaxValue when inapplicable.</summary>
    private static int CostWithoutArguments(IMethodSymbol method)
    {
        if (method.IsStatic || method.IsGenericMethod)
            return int.MaxValue;

        var cost = 0;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.IsParams)
                cost = 2;
            else if (parameter.IsOptional)
                cost = Math.Max(cost, 1);
            else
                return int.MaxValue;
        }

        return cost;
    }
}
