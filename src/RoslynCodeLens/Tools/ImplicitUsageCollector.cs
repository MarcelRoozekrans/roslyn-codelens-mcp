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
    /// extension one included, then the awaiter's IsCompleted and GetResult. The compiler binds
    /// GetAwaiter and GetResult as calls with no arguments and then rejects the method it found if
    /// that has optional parameters or a params array. The await is then an error and Roslyn names
    /// no such method, so none is added here either.
    /// </summary>
    private static void AddAwaitPattern(List<ISymbol> found, SemanticModel model, int position, ITypeSymbol awaitable)
    {
        var getAwaiter = ResolveCallWithoutArguments(
            model.LookupSymbols(position, awaitable, WellKnownMemberNames.GetAwaiter, includeReducedExtensionMethods: true));
        if (getAwaiter is not { Parameters.IsEmpty: true })
            return;

        found.Add(getAwaiter);
        var awaiter = getAwaiter.ReturnType;
        Add(found, model.LookupSymbols(position, awaiter, WellKnownMemberNames.IsCompleted).OfType<IPropertySymbol>().FirstOrDefault());
        if (ResolveCallWithoutArguments(model.LookupSymbols(position, awaiter, WellKnownMemberNames.GetResult)) is { Parameters.IsEmpty: true } getResult)
            found.Add(getResult);
    }

    /// <summary>
    /// The method of a group that a call with no arguments binds to, found in the order overload
    /// resolution uses:
    /// <list type="number">
    /// <item>A generic method cannot infer its type arguments from nothing, so it never applies,
    /// and with an instance receiver a static one does not either.</item>
    /// <item>Extension methods are candidates only when no instance method applies.</item>
    /// <item>The methods of a base type are dropped when a more derived type declares one that
    /// applies. An override counts as declared where the method it overrides is.</item>
    /// <item>Of the methods each type declares, only those with the highest
    /// OverloadResolutionPriority are kept. An override has the priority of the method it
    /// overrides, so it is grouped and ranked with that method. This step keeps at least one method
    /// of every type, so it gives the same result before or after the previous one.</item>
    /// <item>Of the rest, a method that needs no default arguments is preferred, then one that
    /// needs no params array expanded.</item>
    /// </list>
    /// Roslyn does not expose the priority it uses, so it is read from the attribute.
    /// </summary>
    private static IMethodSymbol? ResolveCallWithoutArguments(IEnumerable<ISymbol> group)
    {
        var applicable = new List<Candidate>();
        var anyInstance = false;
        foreach (var method in group.OfType<IMethodSymbol>())
        {
            var cost = CostWithoutArguments(method);
            if (cost == int.MaxValue)
                continue;

            applicable.Add(new Candidate(method, DeclaringType(method), cost, Priority(method)));
            anyInstance |= method.MethodKind != MethodKind.ReducedExtension;
        }

        if (anyInstance)
            applicable.RemoveAll(c => c.Method.MethodKind == MethodKind.ReducedExtension);

        var mostDerived = applicable.FindAll(c => !IsInABaseOfAnother(c, applicable));

        Candidate? best = null;
        foreach (var candidate in mostDerived)
        {
            if (!IsOutrankedInItsType(candidate, mostDerived) && (best is null || candidate.Cost < best.Cost))
                best = candidate;
        }

        return best?.Method;
    }

    /// <param name="DeclaringType">Where the method counts as declared: see <see cref="DeclaringType(IMethodSymbol)"/>.</param>
    /// <param name="Cost">See <see cref="CostWithoutArguments"/>.</param>
    private sealed record Candidate(IMethodSymbol Method, INamedTypeSymbol DeclaringType, int Cost, int Priority);

    /// <summary>
    /// Whether another applicable instance method is declared in a type derived from the one
    /// <paramref name="candidate"/> is declared in. An extension method belongs to no such type.
    /// </summary>
    private static bool IsInABaseOfAnother(Candidate candidate, List<Candidate> applicable)
    {
        foreach (var other in applicable)
        {
            if (other.Method.MethodKind == MethodKind.ReducedExtension)
                continue;

            for (var baseType = other.DeclaringType.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(baseType, candidate.DeclaringType))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Whether a method declared in the same type as <paramref name="candidate"/> has a higher priority.</summary>
    private static bool IsOutrankedInItsType(Candidate candidate, List<Candidate> candidates)
    {
        foreach (var other in candidates)
        {
            if (other.Priority > candidate.Priority
                && SymbolEqualityComparer.Default.Equals(other.DeclaringType, candidate.DeclaringType))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The OverloadResolutionPriority of the method that first declared <paramref name="method"/>,
    /// or of the static method an extension method was reduced from. The compiler ignores the
    /// attribute on an override, and matches it by name.
    /// </summary>
    private static int Priority(IMethodSymbol method)
    {
        var declared = method.ReducedFrom ?? method;
        while (declared.OverriddenMethod is { } overridden)
            declared = overridden;

        foreach (var attribute in declared.OriginalDefinition.GetAttributes())
        {
            if (attribute is
                {
                    AttributeClass: { Name: "OverloadResolutionPriorityAttribute" } attributeClass,
                    ConstructorArguments: [{ Value: int priority }],
                }
                && string.Equals(attributeClass.ContainingNamespace.ToDisplayString(), "System.Runtime.CompilerServices", StringComparison.Ordinal))
                return priority;
        }

        return 0;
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
