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
                var awaitInfo = model.GetAwaitExpressionInfo(awaitExpression);
                Add(found, awaitInfo.GetAwaiterMethod);
                Add(found, awaitInfo.IsCompletedProperty);
                Add(found, awaitInfo.GetResultMethod);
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

    /// <summary>foreach and await foreach. For the latter the info names MoveNextAsync and DisposeAsync.</summary>
    private static void AddForEach(List<ISymbol> found, SemanticModel model, CommonForEachStatementSyntax forEach)
    {
        var info = model.GetForEachStatementInfo(forEach);
        Add(found, info.GetEnumeratorMethod);
        Add(found, info.MoveNextMethod);
        Add(found, info.CurrentProperty);
        Add(found, info.DisposeMethod);

        // foreach (var (key, value) in entries)
        if (forEach is ForEachVariableStatementSyntax deconstructing)
            AddDeconstruction(found, model.GetDeconstructionInfo(deconstructing));
    }

    private static void Add(List<ISymbol> found, ISymbol? symbol)
    {
        if (symbol is not null)
            found.Add(symbol);
    }

    private static void AddDeconstruction(List<ISymbol> found, DeconstructionInfo info)
    {
        Add(found, info.Method);
        foreach (var nested in info.Nested)
            AddDeconstruction(found, nested);
    }

    /// <summary>
    /// Roslyn exposes no public API for the method a using statement or declaration disposes with:
    /// IUsingOperation keeps it internal. It is looked up the way the compiler finds it by pattern,
    /// an accessible parameterless Dispose, or DisposeAsync for await using, inherited ones included.
    /// When the resource type implements IDisposable or IAsyncDisposable, that lookup finds the
    /// implementing method too, unless it is an explicit implementation. Overloads whose parameters
    /// are all optional also satisfy the pattern but are not matched.
    /// </summary>
    private static void AddDispose(
        List<ISymbol> found, SemanticModel model, bool isAsync, ExpressionSyntax resource)
    {
        var type = model.GetTypeInfo(resource).Type;
        if (type is null)
            return;

        var name = isAsync
            ? WellKnownMemberNames.DisposeAsyncMethodName
            : WellKnownMemberNames.DisposeMethodName;

        foreach (var method in model.LookupSymbols(resource.SpanStart, type, name).OfType<IMethodSymbol>())
        {
            if (method.Parameters.IsEmpty)
                found.Add(method);
        }
    }
}
