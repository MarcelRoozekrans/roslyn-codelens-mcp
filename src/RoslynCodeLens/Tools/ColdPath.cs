using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Decides whether an operation runs only when an exception is thrown or handled. The match is conservative: an
/// operation it cannot place on a throw path counts as a normal one, so its allocation is reported.
/// </summary>
internal static class ColdPath
{
    private const string DoesNotReturnNamespace = "System.Diagnostics.CodeAnalysis";
    private const string DoesNotReturnName = "DoesNotReturnAttribute";

    /// <summary>
    /// True when <paramref name="operation"/> is inside a throw, a catch filter or handler, an argument of a call to a
    /// [DoesNotReturn] method, or a block or switch section that ends in a throw and has no way out before it.
    /// </summary>
    public static bool IsCold(IOperation operation)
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
                case IBlockOperation block when EndsInThrow(block.Operations):
                    return true;
                case ISwitchCaseOperation switchCase when switchCase.Body.Contains(current) && EndsInThrow(switchCase.Body):
                    return true;
            }
        }

        return false;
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
