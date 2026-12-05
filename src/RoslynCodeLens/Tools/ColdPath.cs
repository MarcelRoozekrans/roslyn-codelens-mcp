using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Classifies an operation as on a throw path: inside a throw, a catch, an argument of a [DoesNotReturn] call, or a
/// block or switch section that ends in a throw. This is the analysis's classification, not a runtime guarantee: a
/// [DoesNotReturn] method may end the process without throwing. The match is conservative: an operation it cannot
/// place on a throw path counts as a normal one, so its allocation is reported. One instance serves one operation tree
/// and caches what it found about each block.
/// </summary>
internal sealed class ColdPath
{
    private const string DoesNotReturnNamespace = "System.Diagnostics.CodeAnalysis";
    private const string DoesNotReturnName = "DoesNotReturnAttribute";

    private readonly Dictionary<IOperation, bool> _endsInThrow = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// True when <paramref name="operation"/> is inside a throw, a catch filter or handler, an argument of a call to a
    /// [DoesNotReturn] method, or a block or switch section that ends in a throw and has no way out before it. Only
    /// the innermost lambda or local function counts: its body runs where it is invoked, not where it is written.
    /// </summary>
    public bool IsCold(IOperation operation)
    {
        var current = operation;
        for (var parent = operation.Parent; parent is not null; current = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case IThrowOperation:
                    return true;
                case ICatchClauseOperation catchClause when current == catchClause.Handler || current == catchClause.Filter:
                    return true;
                case IInvocationOperation invocation when current is IArgumentOperation && DoesNotReturn(invocation.TargetMethod):
                    return true;
                case IBlockOperation block when EndsInThrow(block, block.Operations):
                    return true;
                case ISwitchCaseOperation switchCase when switchCase.Body.Contains(current) && EndsInThrow(switchCase, switchCase.Body):
                    return true;
                case IAnonymousFunctionOperation or ILocalFunctionOperation:
                    return false;
            }
        }

        return false;
    }

    /// <summary>The innermost lambda or local function <paramref name="operation"/> is in, or null for the body itself.</summary>
    public static IOperation? EnclosingFunction(IOperation operation)
    {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                return parent;
        }

        return null;
    }

    /// <summary>
    /// The compiler recognizes [DoesNotReturn] by its full name, so a polyfill declared in the project counts too.
    /// </summary>
    public static bool DoesNotReturn(IMethodSymbol method)
    {
        foreach (var attribute in (method.ReducedFrom ?? method).OriginalDefinition.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: DoesNotReturnName } type
                && string.Equals(type.ContainingNamespace?.ToDisplayString(), DoesNotReturnNamespace, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Cached per block or switch section: every site inside one asks about it again.</summary>
    private bool EndsInThrow(IOperation owner, ImmutableArray<IOperation> statements)
    {
        if (!_endsInThrow.TryGetValue(owner, out var endsInThrow))
            _endsInThrow[owner] = endsInThrow = EndsInThrow(statements);
        return endsInThrow;
    }

    private static bool EndsInThrow(ImmutableArray<IOperation> statements)
    {
        if (statements.IsEmpty || !Throws(statements[^1]))
            return false;

        // A return, break, continue, goto or yield break anywhere in the block may leave it before the throw, and a
        // loop may run for long before it: its body is the normal work. Ones inside a lambda or local function belong
        // to that function and don't count.
        foreach (var statement in statements)
        {
            if (HasExit(statement))
                return false;
        }

        return true;
    }

    private static bool Throws(IOperation statement) => statement switch
    {
        IThrowOperation => true,
        IExpressionStatementOperation { Operation: IInvocationOperation invocation } => DoesNotReturn(invocation.TargetMethod),
        _ => false,
    };

    private static bool HasExit(IOperation root)
    {
        var stack = new Stack<IOperation>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            switch (current)
            {
                case IReturnOperation or IBranchOperation or ILoopOperation:
                    return true;
                case IAnonymousFunctionOperation or ILocalFunctionOperation:
                    continue;
            }

            foreach (var child in current.ChildOperations)
                stack.Push(child);
        }

        return false;
    }
}
