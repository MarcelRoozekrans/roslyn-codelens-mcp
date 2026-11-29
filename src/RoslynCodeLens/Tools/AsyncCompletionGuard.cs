using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Recognises a blocking read — <c>x.Result</c> or <c>x.GetAwaiter().GetResult()</c> — that only
/// runs once <c>x</c> is known to be complete, so it neither blocks nor deadlocks. That is the
/// documented fast path for a <c>ValueTask</c>, and find_async_violations must not report it.
/// </summary>
/// <remarks>
/// <para>
/// The check is syntactic, with every member it relies on bound, and deliberately conservative:
/// whatever it cannot rule out is reported. The receiver must be a local, parameter or field, named
/// directly or through <c>this.</c>, and not a ref local, a ref, in or out parameter or a ref field,
/// whose storage can be written under another name. For <c>GetResult()</c> it may sit behind the framework's own
/// <c>GetAwaiter()</c> and <c>ConfigureAwait(...)</c>, or be an awaiter local.
/// </para>
/// <para>
/// The guard must test that same symbol with the framework's <c>IsCompleted</c>,
/// <c>IsCompletedSuccessfully</c> or <c>Status == TaskStatus.RanToCompletion</c>, combined only
/// through the built-in <c>!</c>, <c>&amp;&amp;</c> and <c>||</c> on <c>bool</c>. A member that
/// hides one of those, or an extension standing in for one, does not count. A guard counts when
/// the read sits in the branch it selects: an <c>if</c> or <c>else</c> branch, an arm of a
/// conditional expression, the right operand of <c>&amp;&amp;</c> or <c>||</c>, or the statements
/// after an <c>if (...) return/throw/break/continue;</c> early exit in the same block or switch
/// section, with no label in between that a <c>goto</c> could jump to.
/// </para>
/// <para>
/// The receiver must not be written between the guard and the read: assigned, deconstructed into,
/// or passed by ref or out in the guarded region or in a later operand of the guard's condition. A
/// field counts as written under any qualifier. The guard is declined for the whole member when
/// the receiver could change out of sight there: a lambda or local function that assigns it, or a
/// ref to it, as a ref local, a ref return or a ref argument. A read inside a lambda or local
/// function counts only with a guard inside it too, because it may run after any guard outside.
/// </para>
/// <para>
/// Another member can assign a field, or a primary constructor parameter, which is stored in one.
/// For such a receiver the guard is also declined when the guarded region or a later operand of
/// the condition can run any other code: a call, a delegate, a constructor, a property, indexer or
/// event accessor, a user-defined operator, conversion or <c>Deconstruct</c>, a <c>ToString</c>
/// behind string concatenation or interpolation, <c>foreach</c>, <c>using</c>, <c>yield return</c>,
/// or an <c>await</c> of anything but the receiver. Only operations known to run no other code are
/// allowed, together with the receiver's own <c>GetAwaiter</c>, <c>ConfigureAwait</c>,
/// <c>GetResult</c>, <c>await</c> and framework properties. Following calls into other members is
/// not attempted. A local or by-value parameter is safe from this, because no other member can
/// assign it.
/// </para>
/// </remarks>
internal static class AsyncCompletionGuard
{
    /// <summary>
    /// The types whose completion members, <c>GetAwaiter</c> and <c>ConfigureAwait</c> are trusted.
    /// A subclass can hide those members and an extension can stand in for them, returning another
    /// task's awaiter, so a member is matched by the type that declares it, not its name alone.
    /// </summary>
    private static readonly HashSet<string> FrameworkTypes = new(StringComparer.Ordinal)
    {
        "System.Threading.Tasks.Task",
        "System.Threading.Tasks.Task<TResult>",
        "System.Threading.Tasks.ValueTask",
        "System.Threading.Tasks.ValueTask<TResult>",
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.TaskAwaiter<TResult>",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable<TResult>",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable.ConfiguredTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter",
        "System.Runtime.CompilerServices.ValueTaskAwaiter",
        "System.Runtime.CompilerServices.ValueTaskAwaiter<TResult>",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<TResult>",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter",
    };

    /// <summary>
    /// Operations that run no code but their operands'. Anything else in a guarded region may call
    /// into another member, which can reassign a field receiver.
    /// </summary>
    private static readonly HashSet<OperationKind> InertKinds =
    [
        OperationKind.Block,
        OperationKind.VariableDeclarationGroup,
        OperationKind.VariableDeclaration,
        OperationKind.VariableDeclarator,
        OperationKind.VariableInitializer,
        OperationKind.ExpressionStatement,
        OperationKind.Return,
        OperationKind.Branch,
        OperationKind.Labeled,
        OperationKind.Empty,
        OperationKind.Throw,
        OperationKind.Conditional,
        OperationKind.Switch,
        OperationKind.SwitchCase,
        OperationKind.CaseClause,
        OperationKind.Try,
        OperationKind.CatchClause,
        OperationKind.Literal,
        OperationKind.LocalReference,
        OperationKind.ParameterReference,
        OperationKind.FieldReference,
        OperationKind.InstanceReference,
        OperationKind.MethodReference,
        OperationKind.EventReference,
        OperationKind.SimpleAssignment,
        OperationKind.CoalesceAssignment,
        OperationKind.DeclarationExpression,
        OperationKind.Discard,
        OperationKind.Tuple,
        OperationKind.ArrayCreation,
        OperationKind.ArrayInitializer,
        OperationKind.ArrayElementReference,
        OperationKind.DefaultValue,
        OperationKind.TypeOf,
        OperationKind.NameOf,
        OperationKind.SizeOf,
        OperationKind.IsType,
        OperationKind.IsPattern,
        OperationKind.ConstantPattern,
        OperationKind.TypePattern,
        OperationKind.DeclarationPattern,
        OperationKind.DiscardPattern,
        OperationKind.NegatedPattern,
        OperationKind.BinaryPattern,
        OperationKind.RelationalPattern,
        OperationKind.SwitchExpression,
        OperationKind.SwitchExpressionArm,
        OperationKind.ConditionalAccess,
        OperationKind.ConditionalAccessInstance,
        OperationKind.Argument,
        OperationKind.DelegateCreation,
        OperationKind.AnonymousFunction,
        OperationKind.LocalFunction,
        OperationKind.InterpolatedString,
        OperationKind.InterpolatedStringText,
    ];

    /// <summary>
    /// True when the <c>GetResult()</c> call <paramref name="invocation"/> runs only after its task
    /// or awaiter is known to be complete. The caller has already matched it as
    /// <c>receiver.GetResult()</c> on an awaiter.
    /// </summary>
    public static bool IsGetResultGuarded(InvocationExpressionSyntax invocation, SemanticModel model)
    {
        var getResult = (MemberAccessExpressionSyntax)invocation.Expression;

        // An awaiter held in a local: aw.IsCompleted guards aw.GetResult().
        var awaiter = ResolveReceiver(getResult.Expression, model);
        if (awaiter is not null) return IsGuarded(invocation, awaiter, model);

        // x.GetAwaiter().GetResult() or x.ConfigureAwait(...).GetAwaiter().GetResult().
        if (StripFrameworkCall(getResult.Expression, "GetAwaiter", model) is not { } task) return false;
        task = StripFrameworkCall(task, "ConfigureAwait", model) ?? task;

        var receiver = ResolveReceiver(task, model);
        return receiver is not null && IsGuarded(invocation, receiver, model);
    }

    /// <summary>
    /// True when the <c>.Result</c> read <paramref name="resultAccess"/> runs only after its task
    /// is known to be complete.
    /// </summary>
    public static bool IsResultGuarded(MemberAccessExpressionSyntax resultAccess, SemanticModel model)
    {
        var receiver = ResolveReceiver(resultAccess.Expression, model);
        return receiver is not null && IsGuarded(resultAccess, receiver, model);
    }

    /// <summary>
    /// The receiver of <paramref name="expression"/> when it is a call to the framework's own
    /// <paramref name="methodName"/>, which hands back an awaiter or awaitable of that same task.
    /// </summary>
    private static ExpressionSyntax? StripFrameworkCall(ExpressionSyntax expression, string methodName, SemanticModel model) =>
        Unparenthesize(expression) is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } invocation &&
        model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method &&
        string.Equals(method.Name, methodName, StringComparison.Ordinal) &&
        IsFrameworkMember(method)
            ? member.Expression
            : null;

    // A method or property always has a containing type.
    private static bool IsFrameworkMember(ISymbol member) =>
        FrameworkTypes.Contains(member.ContainingType!.OriginalDefinition.ToDisplayString());

    private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parens)
            expression = parens.Expression;
        return expression;
    }

    /// <summary>
    /// The local, parameter or field an expression names directly, or null for anything else.
    /// A property or a call may return a different instance each time, so it never counts. A ref
    /// local, a ref, in or out parameter or a ref field aliases storage that can be written under
    /// another name, such as the field it refers to, so it does not count either.
    /// </summary>
    private static ISymbol? ResolveReceiver(ExpressionSyntax expression, SemanticModel model)
    {
        expression = Unparenthesize(expression);

        var named = expression is IdentifierNameSyntax
                    || expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };
        if (!named) return null;

        var symbol = model.GetSymbolInfo(expression).Symbol;
        return symbol is ILocalSymbol { RefKind: RefKind.None }
            or IParameterSymbol { RefKind: RefKind.None }
            or IFieldSymbol { RefKind: RefKind.None }
            ? symbol
            : null;
    }

    private static bool IsGuarded(ExpressionSyntax read, ISymbol receiver, SemanticModel model) =>
        IsInsideGuard(read, receiver, model) && !CanChangeOutOfSight(read, receiver, model);

    private static bool IsInsideGuard(ExpressionSyntax read, ISymbol receiver, SemanticModel model)
    {
        SyntaxNode child = read;
        for (var parent = read.Parent; ; child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                // The read may run long after any guard around the lambda, by when the captured
                // receiver may have been reassigned.
                case null or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax:
                    return false;

                case IfStatementSyntax ifStatement when child == ifStatement.Statement:
                    if (Implies(ifStatement.Condition, receiver, true, model) &&
                        !CanChangeIn(ifStatement.Statement, receiver, model))
                        return true;
                    break;

                case ElseClauseSyntax { Parent: IfStatementSyntax ifStatement } elseClause:
                    if (Implies(ifStatement.Condition, receiver, false, model) &&
                        !CanChangeIn(elseClause.Statement, receiver, model))
                        return true;
                    break;

                case ConditionalExpressionSyntax conditional when child != conditional.Condition:
                    if (Implies(conditional.Condition, receiver, child == conditional.WhenTrue, model) &&
                        !CanChangeIn(child, receiver, model))
                        return true;
                    break;

                case BinaryExpressionSyntax binary when child == binary.Right && IsBuiltInLogical(binary, model):
                    if (Implies(binary.Left, receiver, binary.IsKind(SyntaxKind.LogicalAndExpression), model) &&
                        !CanChangeIn(binary.Right, receiver, model))
                        return true;
                    break;

                case BlockSyntax block when child is StatementSyntax statement:
                    if (FollowsEarlyExit(block.Statements, statement, receiver, model))
                        return true;
                    break;

                case SwitchSectionSyntax section when child is StatementSyntax statement:
                    if (FollowsEarlyExit(section.Statements, statement, receiver, model))
                        return true;
                    break;
            }
        }
    }

    /// <summary>
    /// True when an earlier statement of <paramref name="statements"/>, a block's or a switch
    /// section's, is <c>if (cond) exit;</c>, with no else, whose condition being false implies the
    /// receiver is complete, and nothing from there up to and including
    /// <paramref name="statement"/> can change the receiver or carries a label. A <c>goto</c> to such a
    /// label would reach the read without passing the exit.
    /// </summary>
    private static bool FollowsEarlyExit(
        SyntaxList<StatementSyntax> statements, StatementSyntax statement, ISymbol receiver, SemanticModel model)
    {
        var index = statements.IndexOf(statement);

        for (var i = index - 1; i >= 0; i--)
        {
            // Walking backwards, a label or a write between the exit and the read invalidates
            // every exit above it too.
            var next = statements[i + 1];
            if (next is LabeledStatementSyntax || CanChangeIn(next, receiver, model)) return false;

            if (statements[i] is IfStatementSyntax { Else: null } exit &&
                AlwaysExits(exit.Statement) &&
                Implies(exit.Condition, receiver, false, model))
                return true;
        }

        return false;
    }

    private static bool AlwaysExits(StatementSyntax statement)
    {
        if (statement is BlockSyntax block)
        {
            if (block.Statements.Count == 0) return false;
            statement = block.Statements[^1];
        }

        return statement is ReturnStatementSyntax or ThrowStatementSyntax
            or BreakStatementSyntax or ContinueStatementSyntax;
    }

    /// <summary>
    /// True when <paramref name="condition"/> evaluating to <paramref name="whenTrue"/> implies the
    /// receiver is complete.
    /// </summary>
    private static bool Implies(ExpressionSyntax condition, ISymbol receiver, bool whenTrue, SemanticModel model)
    {
        switch (condition)
        {
            case ParenthesizedExpressionSyntax parens:
                return Implies(parens.Expression, receiver, whenTrue, model);

            case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.LogicalNotExpression):
                return Implies(prefix.Operand, receiver, !whenTrue, model);

            // a && b is true only when both are; a || b is false only when both are. What the left
            // operand proves holds only if the right one, evaluated after it, cannot replace the
            // receiver.
            case BinaryExpressionSyntax binary when
                IsBuiltInLogical(binary, model) &&
                whenTrue == binary.IsKind(SyntaxKind.LogicalAndExpression):
                return (Implies(binary.Left, receiver, whenTrue, model) && !CanChangeIn(binary.Right, receiver, model)) ||
                       Implies(binary.Right, receiver, whenTrue, model);

            case BinaryExpressionSyntax binary when IsRanToCompletionCheck(binary, receiver, model):
                return binary.IsKind(SyntaxKind.EqualsExpression) == whenTrue;

            case MemberAccessExpressionSyntax member when
                model.GetSymbolInfo(member).Symbol is IPropertySymbol { Name: "IsCompleted" or "IsCompletedSuccessfully" } property &&
                IsFrameworkMember(property):
                return whenTrue && IsReceiver(member.Expression, receiver, model);

            default:
                return false;
        }
    }

    /// <summary>
    /// <c>&amp;&amp;</c> or <c>||</c> on <c>bool</c>. A user-defined one, on a type with
    /// <c>operator true</c> and <c>operator false</c>, can evaluate its right operand and select
    /// the branch whatever its left operand says.
    /// </summary>
    private static bool IsBuiltInLogical(BinaryExpressionSyntax binary, SemanticModel model) =>
        binary.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression &&
        SymbolEqualityComparer.Default.Equals(
            model.GetTypeInfo(binary).Type, model.Compilation.GetSpecialType(SpecialType.System_Boolean));

    /// <summary><c>x.Status == TaskStatus.RanToCompletion</c> or <c>!=</c>, either way round.</summary>
    private static bool IsRanToCompletionCheck(BinaryExpressionSyntax binary, ISymbol receiver, SemanticModel model)
    {
        if (!binary.IsKind(SyntaxKind.EqualsExpression) && !binary.IsKind(SyntaxKind.NotEqualsExpression))
            return false;

        return (IsStatusOf(binary.Left, receiver, model) && IsRanToCompletion(binary.Right, model)) ||
               (IsStatusOf(binary.Right, receiver, model) && IsRanToCompletion(binary.Left, model));
    }

    private static bool IsStatusOf(ExpressionSyntax expression, ISymbol receiver, SemanticModel model) =>
        Unparenthesize(expression) is MemberAccessExpressionSyntax member &&
        model.GetSymbolInfo(member).Symbol is IPropertySymbol { Name: "Status" } status &&
        IsFrameworkMember(status) &&
        IsReceiver(member.Expression, receiver, model);

    private static bool IsRanToCompletion(ExpressionSyntax expression, SemanticModel model) =>
        model.GetSymbolInfo(Unparenthesize(expression)).Symbol is IFieldSymbol
        {
            Name: "RanToCompletion",
            ContainingType: { } type,
        } &&
        string.Equals(type.ToDisplayString(), "System.Threading.Tasks.TaskStatus", StringComparison.Ordinal);

    private static bool IsReceiver(ExpressionSyntax expression, ISymbol receiver, SemanticModel model) =>
        SymbolEqualityComparer.Default.Equals(ResolveReceiver(expression, model), receiver);

    /// <summary>
    /// True when the receiver may hold another value after <paramref name="region"/> runs: the
    /// region writes it, or the receiver is storage another member can assign and the region may
    /// run other code. Other code is not followed, so any of it counts.
    /// </summary>
    private static bool CanChangeIn(SyntaxNode region, ISymbol receiver, SemanticModel model) =>
        IsWrittenIn(region, receiver, model) ||
        (IsAssignableElsewhere(receiver) && RunsOtherCode(region, receiver, model));

    /// <summary>
    /// A field, or a primary constructor parameter, which the compiler stores in a field when a
    /// member uses it. A local or by-value parameter can be assigned only by its own member, whose
    /// lambdas and local functions <see cref="CanChangeOutOfSight"/> checks.
    /// </summary>
    private static bool IsAssignableElsewhere(ISymbol receiver) =>
        receiver is IFieldSymbol ||
        (receiver is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } constructor } &&
         constructor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is TypeDeclarationSyntax));

    /// <summary>
    /// True when an operation in <paramref name="region"/> may run code other than the operations
    /// in <see cref="InertKinds"/> and the receiver's own members. The whole region counts, even
    /// after the read, as it does for writes.
    /// </summary>
    private static bool RunsOtherCode(SyntaxNode region, ISymbol receiver, SemanticModel model) =>
        model.GetOperation(region) is not { } root ||
        root.DescendantsAndSelf().Any(operation => !IsInert(operation, receiver, model));

    private static bool IsInert(IOperation operation, ISymbol receiver, SemanticModel model) => operation switch
    {
        // The receiver's own completion members, and the framework awaiter chain on it.
        IInvocationOperation call =>
            call.TargetMethod.Name is "GetAwaiter" or "ConfigureAwait" or "GetResult" &&
            IsFrameworkMember(call.TargetMethod) &&
            IsOnReceiver(call.Instance, receiver, model),
        IPropertyReferenceOperation property =>
            IsFrameworkMember(property.Property) && IsOnReceiver(property.Instance, receiver, model),
        // Awaiting the completed receiver does not suspend; awaiting anything else lets other code run.
        IAwaitOperation awaited => IsOnReceiver(awaited.Operation, receiver, model),

        // GetEnumerator, MoveNext, Current and Dispose run for foreach; while, do and for run nothing.
        ILoopOperation loop => loop.LoopKind != LoopKind.ForEach,
        IBinaryOperation binary =>
            binary.OperatorMethod is null &&
            !(IsString(binary.Type) && (FormatsValue(binary.LeftOperand) || FormatsValue(binary.RightOperand))),
        ICompoundAssignmentOperation compound =>
            compound.OperatorMethod is null &&
            compound.InConversion.MethodSymbol is null &&
            compound.OutConversion.MethodSymbol is null &&
            !(IsString(compound.Type) && FormatsValue(compound.Value)),
        IUnaryOperation unary => unary.OperatorMethod is null,
        IIncrementOrDecrementOperation step => step.OperatorMethod is null,
        IConversionOperation conversion => conversion.OperatorMethod is null,
        ICoalesceOperation coalesce => coalesce.ValueConversion.MethodSymbol is null,
        IInterpolationOperation hole => !FormatsValue(hole.Expression),
        IDeconstructionAssignmentOperation deconstruction =>
            deconstruction.Syntax is AssignmentExpressionSyntax assignment &&
            !CallsUserCode(model.GetDeconstructionInfo(assignment)),
        _ => InertKinds.Contains(operation.Kind),
    };

    /// <summary>
    /// True when <paramref name="instance"/> is the receiver, directly or behind the framework's own
    /// <c>GetAwaiter()</c> and <c>ConfigureAwait(...)</c>.
    /// </summary>
    private static bool IsOnReceiver(IOperation? instance, ISymbol receiver, SemanticModel model) => instance switch
    {
        IInvocationOperation { TargetMethod.Name: "GetAwaiter" or "ConfigureAwait" } call when IsFrameworkMember(call.TargetMethod) =>
            IsOnReceiver(call.Instance, receiver, model),
        { Syntax: ExpressionSyntax syntax } => IsReceiver(syntax, receiver, model),
        _ => false,
    };

    private static bool IsString(ITypeSymbol? type) => type?.SpecialType == SpecialType.System_String;

    /// <summary>
    /// True when string concatenation or interpolation formats <paramref name="value"/> with its
    /// own <c>ToString</c>, which any type but <c>string</c> may override.
    /// </summary>
    private static bool FormatsValue(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } conversion)
            value = conversion.Operand;
        return !IsString(value.Type);
    }

    /// <summary>A <c>Deconstruct</c> method or a user-defined conversion, at any level.</summary>
    private static bool CallsUserCode(DeconstructionInfo info) =>
        info.Method is not null ||
        info.Conversion?.MethodSymbol is not null ||
        info.Nested.Any(CallsUserCode);

    /// <summary>
    /// True when <paramref name="region"/> assigns the receiver, deconstructs into it, or passes it
    /// by ref or out. The whole region counts, not just the part before the read, because a loop
    /// can run a later write before the read's next iteration.
    /// </summary>
    private static bool IsWrittenIn(SyntaxNode region, ISymbol receiver, SemanticModel model)
    {
        foreach (var node in region.DescendantNodesAndSelf())
        {
            var target = node switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left,
                ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None) &&
                                             !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword) => argument.Expression,
                _ => null,
            };

            if (target is not null && IsStorageOf(target, receiver, model))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when writing <paramref name="target"/> writes the receiver: the receiver under any
    /// qualifier, or an element of a tuple being deconstructed into. An instance field counts
    /// whatever instance qualifies it, because that instance may be this one.
    /// </summary>
    private static bool IsStorageOf(ExpressionSyntax target, ISymbol receiver, SemanticModel model)
    {
        target = Unparenthesize(target);

        if (target is TupleExpressionSyntax tuple)
        {
            foreach (var element in tuple.Arguments)
            {
                if (IsStorageOf(element.Expression, receiver, model)) return true;
            }

            return false;
        }

        return SymbolEqualityComparer.Default.Equals(
            model.GetSymbolInfo(target).Symbol?.OriginalDefinition, receiver.OriginalDefinition);
    }

    /// <summary>
    /// True when the member holding <paramref name="read"/> can change the receiver without a write
    /// the guarded region shows. A lambda or local function that assigns it may be called between
    /// the guard and the read. A ref to it, as a ref local, a ref return, or a ref argument a ref
    /// struct can keep, can be written through under another name.
    /// </summary>
    private static bool CanChangeOutOfSight(SyntaxNode read, ISymbol receiver, SemanticModel model)
    {
        // find_async_violations only asks about reads in a method body.
        var member = read.FirstAncestorOrSelf<MemberDeclarationSyntax>()!;

        foreach (var node in member.DescendantNodes())
        {
            var changes = node switch
            {
                AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax => IsWrittenIn(node, receiver, model),
                RefExpressionSyntax reference => IsStorageOf(reference.Expression, receiver, model),
                ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) =>
                    IsStorageOf(argument.Expression, receiver, model),
                _ => false,
            };

            if (changes) return true;
        }

        return false;
    }
}
