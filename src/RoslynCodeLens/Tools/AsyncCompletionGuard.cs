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
/// Other code can assign a field, a primary constructor parameter, which is stored in one, and a
/// variable a lambda or local function captures from its enclosing method. For such a receiver
/// the guard is also declined when the guarded region writes a ref, out or in parameter, a ref
/// local or field, or <c>this</c> in a struct, any of which may be another name for it, or when
/// code that can run before the read, in the region or a later operand of the condition, may run
/// any other code: a call, a delegate, a constructor, a property, indexer or event accessor, a
/// user-defined operator or conversion, also inside a tuple conversion, a <c>Deconstruct</c>, a
/// <c>ToString</c> behind string concatenation or interpolation, a dynamic operation, another
/// type's static constructor, <c>foreach</c>, <c>using</c>, <c>yield return</c>, or an
/// <c>await</c> of anything but the receiver through the framework's awaiter. Only operations known
/// to run no other code are allowed, with the receiver's own <c>GetAwaiter</c>,
/// <c>ConfigureAwait</c>, <c>GetResult</c> and framework properties. Calls into other members are
/// not followed. Code after the read counts too when the read is in a loop inside the region or the
/// region holds a label or <c>goto</c>, because it can run before the read runs again. A variable
/// of the method that runs the read is safe from this, because no other code can assign it.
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
                    if (Implies(ifStatement.Condition, read, receiver, true, model) &&
                        !CanChangeIn(ifStatement.Statement, read, receiver, model))
                        return true;
                    break;

                case ElseClauseSyntax { Parent: IfStatementSyntax ifStatement } elseClause:
                    if (Implies(ifStatement.Condition, read, receiver, false, model) &&
                        !CanChangeIn(elseClause.Statement, read, receiver, model))
                        return true;
                    break;

                case ConditionalExpressionSyntax conditional when child != conditional.Condition:
                    if (Implies(conditional.Condition, read, receiver, child == conditional.WhenTrue, model) &&
                        !CanChangeIn(child, read, receiver, model))
                        return true;
                    break;

                case BinaryExpressionSyntax binary when child == binary.Right && IsBuiltInLogical(binary, model):
                    if (Implies(binary.Left, read, receiver, binary.IsKind(SyntaxKind.LogicalAndExpression), model) &&
                        !CanChangeIn(binary.Right, read, receiver, model))
                        return true;
                    break;

                case BlockSyntax block when child is StatementSyntax statement:
                    if (FollowsEarlyExit(block.Statements, statement, read, receiver, model))
                        return true;
                    break;

                case SwitchSectionSyntax section when child is StatementSyntax statement:
                    if (FollowsEarlyExit(section.Statements, statement, read, receiver, model))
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
        SyntaxList<StatementSyntax> statements, StatementSyntax statement, SyntaxNode read, ISymbol receiver,
        SemanticModel model)
    {
        var index = statements.IndexOf(statement);

        for (var i = index - 1; i >= 0; i--)
        {
            // Walking backwards, a label or a write between the exit and the read invalidates
            // every exit above it too.
            var next = statements[i + 1];
            if (next is LabeledStatementSyntax || CanChangeIn(next, read, receiver, model)) return false;

            if (statements[i] is IfStatementSyntax { Else: null } exit &&
                AlwaysExits(exit.Statement) &&
                Implies(exit.Condition, read, receiver, false, model))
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
    /// receiver is complete when <paramref name="read"/> runs.
    /// </summary>
    private static bool Implies(
        ExpressionSyntax condition, SyntaxNode read, ISymbol receiver, bool whenTrue, SemanticModel model)
    {
        switch (condition)
        {
            case ParenthesizedExpressionSyntax parens:
                return Implies(parens.Expression, read, receiver, whenTrue, model);

            case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.LogicalNotExpression):
                return Implies(prefix.Operand, read, receiver, !whenTrue, model);

            // a && b is true only when both are; a || b is false only when both are. What the left
            // operand proves holds only if the right one, evaluated after it, cannot replace the
            // receiver.
            case BinaryExpressionSyntax binary when
                IsBuiltInLogical(binary, model) &&
                whenTrue == binary.IsKind(SyntaxKind.LogicalAndExpression):
                return (Implies(binary.Left, read, receiver, whenTrue, model) &&
                        !CanChangeIn(binary.Right, read, receiver, model)) ||
                       Implies(binary.Right, read, receiver, whenTrue, model);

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
    /// True when the receiver may hold another value when <paramref name="read"/> runs after
    /// <paramref name="region"/>: the region writes it, or the receiver is storage other code can
    /// assign and the region writes through another name, or runs other code before the read.
    /// Other code is not followed, so any of it counts.
    /// </summary>
    private static bool CanChangeIn(SyntaxNode region, SyntaxNode read, ISymbol receiver, SemanticModel model) =>
        IsWrittenIn(region, receiver, model) ||
        (IsAssignableElsewhere(receiver, region, model) &&
         (WritesThroughAlias(region, model) || RunsOtherCode(region, read, receiver, model)));

    /// <summary>
    /// A field, or a local or parameter of another method than the one running
    /// <paramref name="region"/>. That covers a primary constructor parameter, which the compiler
    /// stores in a field, and a variable a lambda or local function captures, which its enclosing
    /// method can assign while it runs, for instance when a call in the region resumes an
    /// <c>await</c> of that method inline. A variable of the running method can be assigned only by
    /// that method, whose lambdas and local functions <see cref="CanChangeOutOfSight"/> checks.
    /// </summary>
    private static bool IsAssignableElsewhere(ISymbol receiver, SyntaxNode region, SemanticModel model) =>
        receiver is IFieldSymbol ||
        !SymbolEqualityComparer.Default.Equals(receiver.ContainingSymbol, model.GetEnclosingSymbol(region.SpanStart));

    /// <summary>
    /// True when <paramref name="region"/> writes storage that may be another name for the
    /// receiver: a ref, out or in parameter, a ref local, a ref field, a ref return, or <c>this</c>
    /// in a struct. The whole region counts, as it does for writes. A built-in <c>++</c> or
    /// <c>--</c> works only on numbers, characters, enums and pointers, so it cannot replace a task,
    /// an awaiter or a struct holding one, and a user-defined one is a call.
    /// </summary>
    private static bool WritesThroughAlias(SyntaxNode region, SemanticModel model)
    {
        foreach (var node in region.DescendantNodesAndSelf())
        {
            var target = node switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left,
                ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) ||
                                             argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => argument.Expression,
                _ => null,
            };

            if (target is not null && IsAlias(target, model))
                return true;
        }

        return false;
    }

    private static bool IsAlias(ExpressionSyntax target, SemanticModel model)
    {
        target = Unparenthesize(target);

        if (target is TupleExpressionSyntax tuple)
            return tuple.Arguments.Any(element => IsAlias(element.Expression, model));

        return target is ThisExpressionSyntax ||
               model.GetSymbolInfo(target).Symbol is ILocalSymbol { RefKind: not RefKind.None }
                   or IParameterSymbol { RefKind: not RefKind.None }
                   or IFieldSymbol { RefKind: not RefKind.None }
                   or IPropertySymbol { RefKind: not RefKind.None }
                   or IMethodSymbol { RefKind: not RefKind.None };
    }

    /// <summary>
    /// True when an operation in <paramref name="region"/> that can run before
    /// <paramref name="read"/> may run code other than the operations in <see cref="InertKinds"/>
    /// and the receiver's own members.
    /// </summary>
    private static bool RunsOtherCode(SyntaxNode region, SyntaxNode read, ISymbol receiver, SemanticModel model)
    {
        if (model.GetOperation(region) is not { } root) return true;

        // An implicit conversion of the region, such as a user-defined one to bool on an operand
        // of &&, has the region's syntax but sits above the operation GetOperation returns.
        while (root.Parent is { } parent && parent.Syntax == root.Syntax)
            root = parent;

        var readingType = model.GetEnclosingSymbol(read.SpanStart)?.ContainingType;
        var wholeRegion = CanRunAgainAfterRead(region, read);

        return root.DescendantsAndSelf().Any(operation =>
            !IsInert(operation, receiver, readingType, model) &&
            (wholeRegion || CanRunBefore(operation, read)));
    }

    /// <summary>
    /// True when code after <paramref name="read"/> in the region can run before the read runs
    /// again: the read sits in a loop inside the region or that is the region, or the region holds
    /// a label or a <c>goto</c>, which can jump back. A loop around the whole guard checks again
    /// before each read, so the walk stops at the region.
    /// </summary>
    private static bool CanRunAgainAfterRead(SyntaxNode region, SyntaxNode read)
    {
        if (region.DescendantNodesAndSelf().Any(node => node is LabeledStatementSyntax or GotoStatementSyntax))
            return true;

        foreach (var node in read.Ancestors())
        {
            if (node is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax)
                return true;
            if (node == region)
                return false;
        }

        // A region that does not hold the read runs wholly before it.
        return false;
    }

    /// <summary>
    /// True when <paramref name="operation"/> can run before <paramref name="read"/> completes: it
    /// ends before the read or inside it, or it holds the read and runs some of its own code first.
    /// One that starts after the read runs after it.
    /// </summary>
    private static bool CanRunBefore(IOperation operation, SyntaxNode read)
    {
        var span = operation.Syntax.Span;
        return span.Contains(read.Span)
            ? RunsBeforeOperands(operation, read)
            : span.End <= read.Span.End;
    }

    /// <summary>
    /// True when <paramref name="operation"/>, which holds the read, runs code of its own before
    /// the read: a constructor before the initializer that holds it, a handler constructor before
    /// its holes, and anything not known to run only after its operands.
    /// </summary>
    private static bool RunsBeforeOperands(IOperation operation, SyntaxNode read) => operation switch
    {
        IObjectCreationOperation creation =>
            creation.Initializer is { } initializer && initializer.Syntax.Span.Contains(read.Span),
        IInvocationOperation or IPropertyReferenceOperation or IBinaryOperation or IUnaryOperation
            or IConversionOperation or ICompoundAssignmentOperation or IIncrementOrDecrementOperation
            or ICoalesceOperation or IAwaitOperation or IReturnOperation or IEventAssignmentOperation
            or IDeconstructionAssignmentOperation or IInterpolationOperation or IInterpolatedStringAppendOperation
            or IUsingOperation or IUsingDeclarationOperation => false,
        _ => true,
    };

    private static bool IsInert(IOperation operation, ISymbol receiver, INamedTypeSymbol? readingType, SemanticModel model) => operation switch
    {
        // Every dynamic operation binds at run time, to whatever members it finds.
        _ when IsDynamic(operation.Type) || operation.ChildOperations.Any(child => IsDynamic(child.Type)) => false,

        // The receiver's own completion members, and the framework awaiter chain on it.
        IInvocationOperation call =>
            call.TargetMethod.Name is "GetAwaiter" or "ConfigureAwait" or "GetResult" &&
            IsFrameworkMember(call.TargetMethod) &&
            IsOnReceiver(call.Instance, receiver, model),
        IPropertyReferenceOperation property =>
            IsFrameworkMember(property.Property) && IsOnReceiver(property.Instance, receiver, model),
        // Awaiting the completed receiver through the framework's awaiter does not suspend;
        // awaiting anything else lets other code run.
        IAwaitOperation { Syntax: AwaitExpressionSyntax syntax } awaited =>
            IsOnReceiver(awaited.Operation, receiver, model) && BindsFrameworkAwait(model.GetAwaitExpressionInfo(syntax)),

        // The first use of another type's static field can run its static constructor. The type
        // that holds the read, and the receiver's own type, have run theirs.
        IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } field } =>
            SymbolEqualityComparer.Default.Equals(field.OriginalDefinition, receiver.OriginalDefinition) ||
            field.ContainingType.DeclaringSyntaxReferences.IsEmpty ||
            IsSameOrContaining(field.ContainingType, readingType),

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
        // A conversion between tuple types converts each element, maybe with a user-defined
        // operator that the conversion itself does not show.
        IConversionOperation conversion =>
            conversion.OperatorMethod is null &&
            !(conversion.Operand.Type is INamedTypeSymbol { IsTupleType: true } tuple &&
              !SymbolEqualityComparer.Default.Equals(tuple, conversion.Type)),
        ICoalesceOperation coalesce => coalesce.ValueConversion.MethodSymbol is null,
        IInterpolationOperation hole => !FormatsValue(hole.Expression),
        IDeconstructionAssignmentOperation deconstruction =>
            deconstruction.Syntax is AssignmentExpressionSyntax assignment &&
            !CallsUserCode(model.GetDeconstructionInfo(assignment)),
        _ => InertKinds.Contains(operation.Kind),
    };

    private static bool IsDynamic(ITypeSymbol? type) => type?.TypeKind == TypeKind.Dynamic;

    private static bool BindsFrameworkAwait(AwaitExpressionInfo info) =>
        info.GetAwaiterMethod is { } getAwaiter && IsFrameworkMember(getAwaiter) &&
        info.IsCompletedProperty is { } isCompleted && IsFrameworkMember(isCompleted) &&
        info.GetResultMethod is { } getResult && IsFrameworkMember(getResult);

    private static bool IsSameOrContaining(INamedTypeSymbol type, INamedTypeSymbol? readingType)
    {
        for (var current = readingType; current is not null; current = current.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, type.OriginalDefinition))
                return true;
        }

        return false;
    }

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
