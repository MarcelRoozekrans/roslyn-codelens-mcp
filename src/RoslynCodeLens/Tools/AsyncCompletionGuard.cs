using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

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
/// whose storage can be written under another name, nor a volatile field, which another thread
/// writes. For <c>GetResult()</c> it may sit behind the framework's own
/// <c>GetAwaiter()</c> and <c>ConfigureAwait(...)</c>, or be an awaiter local. Other threads are
/// otherwise not considered: a field that another thread replaces without <c>volatile</c> is not
/// seen. Nor is a write through reflection, a pointer, <c>Unsafe</c> or <c>MemoryMarshal</c>, or
/// in unsafe code, where a scoped ref may escape with only a warning, which step outside the
/// language's ref rules. A
/// <c>ValueTask</c> source is trusted to keep its contract, so a token it reported complete stays
/// complete, and a runtime type test is trusted to run no code, which an
/// <c>IDynamicInterfaceCastable</c> object can break.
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
/// passed by ref or out, given to <c>++</c> or <c>--</c>, or the receiver of a <c>this ref</c>
/// extension method or of a method or property of an <c>extension(ref ...)</c> block, also in a
/// property pattern, in the
/// guarded region or in a later operand of the guard's condition. A field counts as written under
/// any qualifier. A read in a <c>finally</c> inside the region runs after the exception filters
/// of the enclosing <c>catch</c> clauses, so the guard is declined when one of them writes the
/// receiver. The guard is declined for the whole member when the receiver could change out of
/// sight there: a lambda or local function that assigns it, or a ref to it, as a ref local, a ref
/// return, a ref argument, an unscoped out argument the callee can keep, a <c>__makeref</c> or a
/// ref extension receiver. A read inside a lambda or local function
/// counts only with a guard inside it too, because it may run after any guard outside.
/// </para>
/// <para>
/// Other code can assign a field, a primary constructor parameter, which is stored in one, and a
/// variable a lambda, local function or query captures from its enclosing method, unless that
/// method never assigns it after declaring it, and, for a local, holds no label or <c>goto</c>,
/// which could run its declaration again. For such a receiver a <c>ValueTask</c>'s
/// <c>IsCompleted</c> or <c>IsCompletedSuccessfully</c> does not count, because it can call the
/// task's <c>IValueTaskSource</c>, and a region that catches an exception or reads in a
/// <c>finally</c> does not either, because the runtime's <c>FirstChanceException</c> handlers
/// and any caller's exception filters can run first. Neither applies to a readonly field that is
/// static or of a class, which only its constructors assign. The guard is also declined
/// when, before the read, the guarded region or a later operand of the condition writes through
/// another name for it, or may run any other code. Another name is a ref, out or in parameter, a ref local
/// or field, or <c>this</c> in a struct, of a type identity-convertible to the receiver's, or a
/// construction of the same generic type that holds a type parameter, and for a field of a struct
/// any location of that struct's type, by the same rule. Other code is a call, a delegate, a
/// constructor, a property, indexer or event accessor, a user-defined operator or conversion, also
/// inside a tuple conversion, nullable or with a dynamic element, or before a compound assignment's
/// value, a <c>Deconstruct</c>, a <c>ToString</c> behind string concatenation or interpolation, a
/// dynamic operation, the static constructor of another type or construction outside the core
/// library, the reading type's own static initializers when it has no explicit static
/// constructor, a struct's own explicit static constructor inside its instance methods,
/// <c>foreach</c>, <c>using</c>, <c>yield return</c>, or an <c>await</c> of anything
/// but the receiver through the framework's awaiter, or of the receiver with
/// <c>ConfigureAwaitOptions</c> that may hold <c>ForceYielding</c>. Only operations known to run
/// no other code are allowed, with the receiver's own
/// <c>GetAwaiter</c>, <c>ConfigureAwait</c>, <c>GetResult</c> and framework properties, and the
/// framework's length and elements of a string, an array or a span, also through an index from the
/// end. A <c>nameof</c> operand is not run. Calls into other members are not followed. Code after
/// the read counts too when the read is in a loop that is or lies inside the region, or the region
/// holds a label or <c>goto</c>, because it can run before the read runs again. A variable of the
/// method that runs the read is safe from this, because no other code can assign it.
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
    /// The types whose completion members can run user code: a <c>ValueTask</c> backed by an
    /// <c>IValueTaskSource</c> asks the source for its status, so <c>IsCompleted</c> and
    /// <c>IsCompletedSuccessfully</c> on it, or on its awaiters, call into that source.
    /// </summary>
    private static readonly HashSet<string> ValueTaskTypes = new(StringComparer.Ordinal)
    {
        "System.Threading.Tasks.ValueTask",
        "System.Threading.Tasks.ValueTask<TResult>",
        "System.Runtime.CompilerServices.ValueTaskAwaiter",
        "System.Runtime.CompilerServices.ValueTaskAwaiter<TResult>",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter",
    };

    /// <summary>
    /// The local, parameter or field an expression names directly, or null for anything else.
    /// A property or a call may return a different instance each time, so it never counts. A ref
    /// local, a ref, in or out parameter or a ref field aliases storage that can be written under
    /// another name, such as the field it refers to, so it does not count either. Nor does a
    /// volatile field, which another thread is expected to write between any two reads.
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
            or IFieldSymbol { RefKind: RefKind.None, IsVolatile: false }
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
                // receiver may have been reassigned. A query's clauses are lambdas too.
                case null or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax
                    or MemberDeclarationSyntax:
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

            // A ValueTask's check can call its IValueTaskSource, which can replace a receiver that
            // other code can assign before the check returns true for the old value.
            case MemberAccessExpressionSyntax member when
                model.GetSymbolInfo(member).Symbol is IPropertySymbol { Name: "IsCompleted" or "IsCompletedSuccessfully" } property &&
                IsFrameworkMember(property):
                return whenTrue && IsReceiver(member.Expression, receiver, model) &&
                       !(ValueTaskTypes.Contains(property.ContainingType.OriginalDefinition.ToDisplayString()) &&
                         IsAssignableElsewhere(receiver, member, model) && !IsReadOnlyOutsideStruct(receiver));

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
    /// assign and, before the read, the region writes through another name for it or runs other
    /// code. Other code is not followed, so any of it counts.
    /// </summary>
    private static bool CanChangeIn(SyntaxNode region, SyntaxNode read, ISymbol receiver, SemanticModel model)
    {
        if (IsWrittenIn(region, receiver, model)) return true;

        var readInFinally = IsInFinallyWithin(region, read);
        if (readInFinally && IsWrittenByEnclosingFilter(read, receiver, model)) return true;
        if (!IsAssignableElsewhere(receiver, region, model)) return false;

        // An exception, also one thrown by an operation that runs no other code, runs the
        // runtime's FirstChanceException handlers before a catch in the region, and every
        // caller's exception filters before a finally there.
        if ((readInFinally || region.DescendantNodesAndSelf().Any(node => node is CatchClauseSyntax)) &&
            !IsReadOnlyOutsideStruct(receiver))
            return true;

        var wholeRegion = CanRunAgainAfterRead(region, read);
        return WritesThroughAlias(region, read, wholeRegion, receiver, model) ||
               RunsOtherCode(region, read, wholeRegion, receiver, model);
    }

    /// <summary>
    /// A readonly field that is static or belongs to a class. Only its type's static
    /// constructor, or its own instance's constructor or init accessors, can assign it, and none
    /// of them can run again while a member of that instance or type runs. A readonly field of a
    /// struct is part of <c>this</c>, which the storage holding the struct can overwrite.
    /// </summary>
    private static bool IsReadOnlyOutsideStruct(ISymbol receiver) =>
        receiver is IFieldSymbol { IsReadOnly: true } field && (field.IsStatic || field.ContainingType.IsReferenceType);

    /// <summary>
    /// True when <paramref name="read"/> sits in a <c>finally</c> block inside
    /// <paramref name="region"/>. An exception thrown in its <c>try</c> block, also by an
    /// operation that runs no other code, such as <c>throw</c>, runs the filter of every enclosing
    /// <c>catch</c> up the stack before the <c>finally</c>.
    /// </summary>
    private static bool IsInFinallyWithin(SyntaxNode region, SyntaxNode read) =>
        region.Span.Contains(read.Span) &&
        read.Ancestors().TakeWhile(node => node != region).Any(node => node is FinallyClauseSyntax);

    /// <summary>
    /// True when the exception filter of a <c>try</c> statement around <paramref name="read"/>
    /// writes the receiver. A filter inside the guarded region is also seen by the region's own
    /// write scan; one outside it runs between the guard and a read in a <c>finally</c>.
    /// </summary>
    private static bool IsWrittenByEnclosingFilter(SyntaxNode read, ISymbol receiver, SemanticModel model) =>
        read.Ancestors().OfType<TryStatementSyntax>()
            .SelectMany(statement => statement.Catches)
            .Any(clause => clause.Filter is { } filter && IsWrittenIn(filter.FilterExpression, receiver, model));

    /// <summary>
    /// A field, or a local or parameter of another method than the one running
    /// <paramref name="region"/>, or read in a query clause. That covers a primary constructor
    /// parameter, which the compiler stores in a field, and a variable a lambda, local function or
    /// query captures, which its enclosing method can assign while it runs, for instance when a
    /// call in the region resumes an <c>await</c> of that method inline. A captured variable that
    /// its method never assigns after declaring it cannot change. A variable of the running method
    /// can be assigned only by that method, whose lambdas and local functions
    /// <see cref="CanChangeOutOfSight"/> checks.
    /// </summary>
    private static bool IsAssignableElsewhere(ISymbol receiver, SyntaxNode region, SemanticModel model) =>
        receiver is IFieldSymbol ||
        ((!SymbolEqualityComparer.Default.Equals(receiver.ContainingSymbol, model.GetEnclosingSymbol(region.SpanStart)) ||
          region.Ancestors().Any(node => node is QueryExpressionSyntax)) &&
         !IsNeverReassigned(receiver, model));

    /// <summary>
    /// True when the receiver is a local or parameter of an ordinary method, lambda or local
    /// function whose single declaration never assigns it, deconstructs into it, passes it by ref
    /// or out, or calls a this-ref extension on it. <see cref="CanChangeOutOfSight"/> has ruled
    /// out writes by lambdas and refs to it. A constructor parameter may be a primary
    /// constructor's, which any member can assign. A local's declaration runs again, in the same
    /// scope, when a <c>goto</c> jumps back over it, so a function with labels or jumps does not
    /// count; a declaration in a loop body is a new variable on each iteration.
    /// </summary>
    private static bool IsNeverReassigned(ISymbol receiver, SemanticModel model) =>
        receiver.ContainingSymbol is IMethodSymbol { MethodKind: not MethodKind.Constructor, DeclaringSyntaxReferences: [var declaration] } &&
        declaration.GetSyntax() is var function &&
        !IsWrittenIn(function, receiver, model) &&
        (receiver is not ILocalSymbol ||
         !function.DescendantNodes().Any(node => node is LabeledStatementSyntax or GotoStatementSyntax));

    /// <summary>
    /// True when <paramref name="region"/>, before <paramref name="read"/> or anywhere when
    /// <paramref name="wholeRegion"/>, writes storage that may be another name for the receiver.
    /// A built-in <c>++</c> or <c>--</c> works only on numbers, characters, enums and pointers, so
    /// it cannot replace a task, an awaiter or a struct holding one, and a user-defined one is a
    /// call.
    /// </summary>
    private static bool WritesThroughAlias(
        SyntaxNode region, SyntaxNode read, bool wholeRegion, ISymbol receiver, SemanticModel model)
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

            if (target is not null && (wholeRegion || EndsBefore(node.Span, read)) && MayAlias(target, receiver, model))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when writing <paramref name="target"/> may write the receiver under another name: a
    /// ref, out or in parameter, a ref local, a ref field, a ref return, or <c>this</c>, of a type
    /// whose storage can overlap the receiver's. When the receiver is a field of a struct, read
    /// through <c>this</c>, any location of that struct's type may be <c>this</c>, such as an
    /// array element or another object's field.
    /// </summary>
    private static bool MayAlias(ExpressionSyntax target, ISymbol receiver, SemanticModel model)
    {
        target = Unparenthesize(target);

        if (target is TupleExpressionSyntax tuple)
            return tuple.Arguments.Any(element => MayAlias(element.Expression, receiver, model));
        if (target is DeclarationExpressionSyntax)
            return false;
        // c ? ref a : ref b writes whichever ref it picks.
        if (target is ConditionalExpressionSyntax { WhenTrue: RefExpressionSyntax whenTrue, WhenFalse: RefExpressionSyntax whenFalse })
            return MayAlias(whenTrue.Expression, receiver, model) || MayAlias(whenFalse.Expression, receiver, model);

        var symbol = model.GetSymbolInfo(target).Symbol;
        var reference = target is ThisExpressionSyntax ||
                        symbol is ILocalSymbol { RefKind: not RefKind.None }
                            or IParameterSymbol { RefKind: not RefKind.None }
                            or IFieldSymbol { RefKind: not RefKind.None }
                            or IPropertySymbol { RefKind: not RefKind.None }
                            or IMethodSymbol { RefKind: not RefKind.None };
        var location = OwningStruct(receiver) is not null &&
                       symbol is not (ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None } or IDiscardSymbol);

        return (reference || location) && CanOverlap(model.GetTypeInfo(target).Type, receiver, model.Compilation);
    }

    /// <summary>
    /// True when storage of <paramref name="type"/> can overlap the receiver's. A ref's type is
    /// identity-convertible to the type of what it refers to, so only such a type can be a ref to
    /// the receiver, or one that may become it once type arguments are substituted. Inside a
    /// struct that owns the receiver, the struct itself, or a struct that holds it in a field, can
    /// be overwritten as a whole. A type parameter or an unknown type may be anything.
    /// </summary>
    private static bool CanOverlap(ITypeSymbol? type, ISymbol receiver, Compilation compilation)
    {
        var receiverType = receiver switch
        {
            IFieldSymbol field => field.Type,
            ILocalSymbol local => local.Type,
            _ => ((IParameterSymbol)receiver).Type,
        };

        if (type is null or ITypeParameterSymbol or IErrorTypeSymbol || IsDynamic(type) || receiverType is ITypeParameterSymbol)
            return true;

        return MayBeSameType(type, receiverType, compilation) ||
               (OwningStruct(receiver) is { } owner &&
                HoldsStruct(type, owner, compilation, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default)));
    }

    /// <summary>
    /// True when <paramref name="first"/> and <paramref name="second"/> may be the same type: an
    /// identity conversion joins them, which ignores tuple element names and treats
    /// <c>dynamic</c> as <c>object</c>, or they are constructions of one generic type and either
    /// still holds a type parameter.
    /// </summary>
    private static bool MayBeSameType(ITypeSymbol first, ITypeSymbol second, Compilation compilation) =>
        compilation.ClassifyCommonConversion(first, second).IsIdentity ||
        (SymbolEqualityComparer.Default.Equals(first.OriginalDefinition, second.OriginalDefinition) &&
         (HoldsTypeParameter(first) || HoldsTypeParameter(second)));

    private static bool HoldsTypeParameter(ITypeSymbol type) =>
        type is ITypeParameterSymbol ||
        (type is IArrayTypeSymbol array && HoldsTypeParameter(array.ElementType)) ||
        (type is INamedTypeSymbol named &&
         (named.TypeArguments.Any(HoldsTypeParameter) || (named.ContainingType is { } outer && HoldsTypeParameter(outer))));

    /// <summary>
    /// The struct whose <c>this</c> holds the receiver: the struct declaring an instance field
    /// receiver, or a struct whose constructor declares a parameter receiver, which may be a
    /// primary constructor's.
    /// </summary>
    private static INamedTypeSymbol? OwningStruct(ISymbol receiver) => receiver switch
    {
        IFieldSymbol { IsStatic: false, ContainingType: { IsValueType: true } type } => type,
        IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { IsValueType: true } type } } => type,
        _ => null,
    };

    private static bool HoldsStruct(ITypeSymbol type, INamedTypeSymbol owner, Compilation compilation, HashSet<ITypeSymbol> seen) =>
        type is ITypeParameterSymbol ||
        (type.IsValueType && seen.Add(type) &&
         (MayBeSameType(type, owner, compilation) ||
          type.GetMembers().OfType<IFieldSymbol>().Any(field => !field.IsStatic && HoldsStruct(field.Type, owner, compilation, seen))));

    /// <summary>True when <paramref name="span"/> lies before <paramref name="read"/> ends and does not hold it.</summary>
    private static bool EndsBefore(TextSpan span, SyntaxNode read) =>
        !span.Contains(read.Span) && span.End <= read.Span.End;

    /// <summary>
    /// True when an operation in <paramref name="region"/> that can run before
    /// <paramref name="read"/>, or anywhere when <paramref name="wholeRegion"/>, may run code other
    /// than the operations in <see cref="InertKinds"/> and the receiver's own members.
    /// </summary>
    private static bool RunsOtherCode(
        SyntaxNode region, SyntaxNode read, bool wholeRegion, ISymbol receiver, SemanticModel model)
    {
        if (model.GetOperation(region) is not { } root) return true;

        // An implicit conversion of the region, such as a user-defined one to bool on an operand
        // of &&, has the region's syntax but sits above the operation GetOperation returns.
        while (root.Parent is { } parent && parent.Syntax == root.Syntax)
            root = parent;

        // The member that holds the read, outside any lambda or local function in it.
        var reader = model.GetEnclosingSymbol(read.SpanStart);
        while (reader is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            reader = reader.ContainingSymbol;

        return RuntimeOperations(root).Any(operation =>
            !IsInert(operation, receiver, reader, model) &&
            (wholeRegion || CanRunBefore(operation, read)));
    }

    /// <summary>
    /// <paramref name="root"/> and its descendants, except the operand of a <c>nameof</c>, which
    /// is only named, never run. <c>typeof</c>, <c>sizeof</c> and an omitted argument's default
    /// value have no operand that runs code.
    /// </summary>
    private static IEnumerable<IOperation> RuntimeOperations(IOperation root)
    {
        var pending = new Stack<IOperation>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var operation = pending.Pop();
            yield return operation;

            if (operation is INameOfOperation) continue;
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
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
            : EndsBefore(span, read);
    }

    /// <summary>
    /// True when <paramref name="operation"/>, which holds the read, runs code of its own before
    /// the read: a constructor before the initializer that holds it, a handler constructor before
    /// its holes, a user-defined <c>&amp;&amp;</c> or <c>||</c>, whose <c>operator false</c> or
    /// <c>operator true</c> runs on the left operand before the right one, a compound assignment's
    /// user-defined conversion of its target before the value, and anything not known to run only
    /// after its operands. String concatenation formats its left operand, or a compound
    /// assignment's target, before it evaluates the right operand.
    /// </summary>
    private static bool RunsBeforeOperands(IOperation operation, SyntaxNode read) => operation switch
    {
        IObjectCreationOperation creation =>
            creation.Initializer is { } initializer && initializer.Syntax.Span.Contains(read.Span),
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr, OperatorMethod: not null } =>
            true,
        IBinaryOperation { OperatorMethod: null } concatenation when IsString(concatenation.Type) =>
            FormatsValue(concatenation.LeftOperand) && !concatenation.LeftOperand.Syntax.Span.Contains(read.Span),
        ICompoundAssignmentOperation compound =>
            compound.InConversion.MethodSymbol is not null ||
            (IsConcatenation(compound) && FormatsValue(compound.Target) && !compound.Target.Syntax.Span.Contains(read.Span)),
        IInvocationOperation or IPropertyReferenceOperation or IBinaryOperation or IUnaryOperation
            or IConversionOperation or IIncrementOrDecrementOperation
            or ICoalesceOperation or IAwaitOperation or IReturnOperation or IEventAssignmentOperation
            or IDeconstructionAssignmentOperation or IInterpolationOperation or IInterpolatedStringAppendOperation
            or IUsingOperation or IUsingDeclarationOperation => false,
        _ => true,
    };

    private static bool IsInert(IOperation operation, ISymbol receiver, ISymbol? reader, SemanticModel model) => operation switch
    {
        // Every dynamic operation binds at run time, to whatever members it finds.
        _ when IsDynamic(operation.Type) || operation.ChildOperations.Any(child => IsDynamic(child.Type)) => false,

        // The receiver's own completion members, and the framework awaiter chain on it.
        IInvocationOperation call =>
            call.TargetMethod.Name is "GetAwaiter" or "ConfigureAwait" or "GetResult" &&
            IsFrameworkMember(call.TargetMethod) &&
            IsOnReceiver(call.Instance, receiver, model),
        IPropertyReferenceOperation property =>
            (IsFrameworkMember(property.Property) && IsOnReceiver(property.Instance, receiver, model)) ||
            IsIntrinsic(property.Property),
        // Awaiting the completed receiver through the framework's awaiter does not suspend, unless
        // ConfigureAwaitOptions.ForceYielding makes it; awaiting anything else lets other code run.
        IAwaitOperation { Syntax: AwaitExpressionSyntax syntax } awaited =>
            IsOnReceiver(awaited.Operation, receiver, model) && BindsFrameworkAwait(model.GetAwaitExpressionInfo(syntax)) &&
            !MayForceYield(awaited.Operation),

        // The first use of another type's static field or event can run its static constructor.
        // The type that holds the read, and the receiver's own type, have run theirs. An outer
        // type and another construction of a generic type have their own.
        IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } field } =>
            SymbolEqualityComparer.Default.Equals(field, receiver) ||
            RunsNoTypeInitializer(field.ContainingType, reader, model.Compilation),
        IEventReferenceOperation { Event: { IsStatic: true } staticEvent } =>
            RunsNoTypeInitializer(staticEvent.ContainingType, reader, model.Compilation),
        // s[^1] reads the length, then an element.
        IImplicitIndexerReferenceOperation indexer => IsIntrinsic(indexer.IndexerSymbol) && IsIntrinsic(indexer.LengthSymbol),

        // GetEnumerator, MoveNext, Current and Dispose run for foreach; while, do and for run nothing.
        ILoopOperation loop => loop.LoopKind != LoopKind.ForEach,
        IBinaryOperation binary =>
            binary.OperatorMethod is null &&
            !(IsString(binary.Type) && (FormatsValue(binary.LeftOperand) || FormatsValue(binary.RightOperand))),
        ICompoundAssignmentOperation compound =>
            compound.OperatorMethod is null &&
            compound.InConversion.MethodSymbol is null &&
            compound.OutConversion.MethodSymbol is null &&
            !(IsConcatenation(compound) && (FormatsValue(compound.Target) || FormatsValue(compound.Value))),
        IUnaryOperation unary => unary.OperatorMethod is null,
        IIncrementOrDecrementOperation step => step.OperatorMethod is null,
        // A conversion between tuple types converts each element, maybe with a user-defined
        // operator that the conversion itself does not show.
        IConversionOperation conversion =>
            conversion.OperatorMethod is null &&
            !(UnwrapNullable(conversion.Operand.Type) is INamedTypeSymbol { IsTupleType: true } tuple &&
              TupleConversionRunsCode(tuple, conversion.Type, model.Compilation)),
        ICoalesceOperation coalesce =>
            coalesce.ValueConversion.MethodSymbol is null &&
            !(UnwrapNullable(coalesce.Value.Type) is INamedTypeSymbol { IsTupleType: true } coalesced &&
              TupleConversionRunsCode(coalesced, coalesce.Type, model.Compilation)),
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

    /// <summary>
    /// True when <paramref name="awaited"/>, the receiver behind the framework's own
    /// <c>GetAwaiter()</c> and <c>ConfigureAwait(...)</c>, may be configured with
    /// <c>ConfigureAwaitOptions.ForceYielding</c>, which suspends even on a completed task: options
    /// that are not a compile-time constant, or a constant that holds that flag.
    /// <c>ConfigureAwait(bool)</c> never forces a yield.
    /// </summary>
    private static bool MayForceYield(IOperation? awaited)
    {
        for (; awaited is IInvocationOperation call; awaited = call.Instance)
        {
            if (call.TargetMethod.Parameters is not [{ Type: INamedTypeSymbol { TypeKind: TypeKind.Enum } options }])
                continue;

            var forceYielding = options.GetMembers("ForceYielding").OfType<IFieldSymbol>().Single().ConstantValue;
            if (call.Arguments[0].Value.ConstantValue is not { HasValue: true } value ||
                (Convert.ToInt64(value.Value, CultureInfo.InvariantCulture) &
                 Convert.ToInt64(forceYielding, CultureInfo.InvariantCulture)) != 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when using a static member of <paramref name="type"/> from
    /// <paramref name="reader"/> runs no static constructor: the type comes from the core
    /// library, whose initializers run no user code, or it is the reader's type, with the same type
    /// arguments, and has initialized already. Another referenced assembly may define a static
    /// constructor that does anything. Without an explicit static constructor a type is
    /// beforefieldinit, and its static initializers may first run when one of its static fields is
    /// used, so it counts as initialized only when it has none. A struct's explicit static
    /// constructor runs at its first static member use or explicit constructor call, not when an
    /// instance is created as a default value, so an instance method of the struct may run before
    /// it.
    /// </summary>
    private static bool RunsNoTypeInitializer(INamedTypeSymbol type, ISymbol? reader, Compilation compilation) =>
        (type.DeclaringSyntaxReferences.IsEmpty &&
         SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.ObjectType.ContainingAssembly)) ||
        (SymbolEqualityComparer.Default.Equals(type, reader?.ContainingType) &&
         (type.StaticConstructors.Any(constructor => !constructor.IsImplicitlyDeclared)
             ? !type.IsValueType || reader is { IsStatic: true } or IMethodSymbol { MethodKind: MethodKind.Constructor }
             : !HasStaticInitializers(type)));

    private static bool HasStaticInitializers(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences.Any(reference =>
            reference.GetSyntax() is TypeDeclarationSyntax declaration &&
            declaration.Members.Any(member => member switch
            {
                BaseFieldDeclarationSyntax field => field.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                                                    field.Declaration.Variables.Any(variable => variable.Initializer is not null),
                PropertyDeclarationSyntax property => property.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                                                      property.Initializer is not null,
                _ => false,
            }));

    /// <summary>
    /// Properties that run no code but the runtime's: the length and elements of a string, an
    /// array or a span, from the framework's own assembly. They are sealed, so nothing can
    /// override them.
    /// </summary>
    private static bool IsIntrinsic(ISymbol? member) =>
        member is IPropertySymbol { Name: "Length" or "this[]", ContainingType: { DeclaringSyntaxReferences.IsEmpty: true } type } &&
        type.OriginalDefinition.ToDisplayString() is "string" or "System.Array" or "System.Span<T>" or "System.ReadOnlySpan<T>";

    /// <summary>
    /// True when converting the tuple type <paramref name="from"/> to <paramref name="to"/> may
    /// run a user-defined conversion on an element, at any depth. Boxing runs nothing. A nullable
    /// source or target converts its underlying type. A dynamic element converts at run time,
    /// maybe through a user-defined conversion.
    /// </summary>
    private static bool TupleConversionRunsCode(INamedTypeSymbol from, ITypeSymbol? to, Compilation compilation)
    {
        if (UnwrapNullable(to) is not INamedTypeSymbol { IsTupleType: true } target)
            return false;

        for (var i = 0; i < from.TupleElements.Length; i++)
        {
            var source = from.TupleElements[i].Type;
            var destination = target.TupleElements[i].Type;
            var runsCode = UnwrapNullable(source) is INamedTypeSymbol { IsTupleType: true } nested &&
                           UnwrapNullable(destination) is INamedTypeSymbol { IsTupleType: true }
                ? TupleConversionRunsCode(nested, destination, compilation)
                : IsDynamic(source) || compilation.ClassifyCommonConversion(source, destination).MethodSymbol is not null;
            if (runsCode) return true;
        }

        return false;
    }

    private static ITypeSymbol? UnwrapNullable(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;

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

    /// <summary>A built-in <c>+=</c> on a string target or with a string value concatenates.</summary>
    private static bool IsConcatenation(ICompoundAssignmentOperation compound) =>
        compound is { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null } &&
        (IsString(compound.Target.Type) || IsString(compound.Value.Type));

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
    /// True when <paramref name="region"/> assigns the receiver, deconstructs into it, passes it
    /// by ref or out, applies <c>++</c> or <c>--</c> to it, which assigns the result of a static
    /// operator and passes the receiver of an instance one by ref, or uses it as the receiver of a
    /// <c>this ref</c> extension. The whole region counts, not just the part before the read,
    /// because a loop can run a later write before the read's next iteration.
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
                PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression
                                                                      or SyntaxKind.PreDecrementExpression => prefix.Operand,
                PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression
                                                                         or SyntaxKind.PostDecrementExpression => postfix.Operand,
                _ => RefExtensionReceiver(node, model),
            };

            // out var t and (var t, ...) = ... declare new locals rather than replacing one.
            if (target is not null && IsStorageOf(target, receiver, model, declarations: false))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The receiver expression of a use of an extension that takes it by ref, and may assign it
    /// or keep a ref to it: a call to a <c>this ref</c> extension method, or a call to a method or
    /// a use of a property, through its getter or setter, of an <c>extension(ref ...)</c> block,
    /// also as the first member of a property pattern, which gets the matched expression by ref.
    /// </summary>
    private static ExpressionSyntax? RefExtensionReceiver(SyntaxNode node, SemanticModel model) => node switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation
            when TakesReceiverByRef(model.GetSymbolInfo(invocation).Symbol) => access.Expression,
        MemberAccessExpressionSyntax access
            when model.GetSymbolInfo(access).Symbol is IPropertySymbol property && TakesReceiverByRef(property) => access.Expression,
        SubpatternSyntax { ExpressionColon.Expression: var path }
            when model.GetSymbolInfo(FirstMember(path)).Symbol is IPropertySymbol property && TakesReceiverByRef(property) =>
            PatternInput(node),
        _ => null,
    };

    /// <summary><c>A</c> in the extended property pattern <c>{ A.B.C: ... }</c>, which applies to the input.</summary>
    private static ExpressionSyntax FirstMember(ExpressionSyntax path)
    {
        while (path is MemberAccessExpressionSyntax access)
            path = access.Expression;
        return path;
    }

    /// <summary>
    /// The expression matched by the innermost <c>is</c>, <c>switch</c> expression or
    /// <c>switch</c> statement holding <paramref name="subpattern"/>. A nested subpattern applies
    /// to a member's value instead, but counting the outer input only reports more.
    /// </summary>
    private static ExpressionSyntax? PatternInput(SyntaxNode subpattern) =>
        subpattern.Ancestors()
            .Select(node => node switch
            {
                IsPatternExpressionSyntax isPattern => isPattern.Expression,
                SwitchExpressionSyntax switchExpression => switchExpression.GoverningExpression,
                SwitchStatementSyntax switchStatement => switchStatement.Expression,
                _ => null,
            })
            .FirstOrDefault(input => input is not null);

    private static bool TakesReceiverByRef(ISymbol? member) =>
        (member is IMethodSymbol { ReducedFrom: { } extension } && extension.Parameters[0].RefKind == RefKind.Ref) ||
        member?.ContainingType is { IsExtension: true, ExtensionParameter.RefKind: RefKind.Ref };

    /// <summary>
    /// True when writing <paramref name="target"/> writes the receiver: the receiver under any
    /// qualifier, or an element of a tuple being deconstructed into. An instance field counts
    /// whatever instance qualifies it, because that instance may be this one. With
    /// <paramref name="declarations"/>, a declaration such as <c>out Task&lt;int&gt; t</c> counts
    /// for the local it declares.
    /// </summary>
    private static bool IsStorageOf(ExpressionSyntax target, ISymbol receiver, SemanticModel model, bool declarations = true)
    {
        target = Unparenthesize(target);

        if (target is TupleExpressionSyntax tuple)
        {
            foreach (var element in tuple.Arguments)
            {
                if (IsStorageOf(element.Expression, receiver, model, declarations)) return true;
            }

            return false;
        }

        if (target is DeclarationExpressionSyntax declaration)
        {
            return declarations &&
                   declaration.Designation is SingleVariableDesignationSyntax declared &&
                   SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(declared), receiver.OriginalDefinition);
        }

        var symbol = model.GetSymbolInfo(target).Symbol;
        return SymbolEqualityComparer.Default.Equals(symbol?.OriginalDefinition, receiver.OriginalDefinition);
    }

    /// <summary>
    /// True when the method an out argument goes to may keep a ref to it: the parameter is not
    /// scoped, and the method returns by ref, returns a ref struct, is a member of one, or takes
    /// one by ref. Otherwise the ref has nowhere to go once the call returns. A ref readonly
    /// return cannot be written through, and a C# 14 extension receiver, which is not among the
    /// parameters, holds a value that outlives the call and so cannot take the ref.
    /// </summary>
    private static bool MayKeepOutRef(IOperation? argument)
    {
        if (argument is not IArgumentOperation { Parameter: { } parameter })
            return true;
        if (parameter.ScopedKind == ScopedKind.ScopedRef)
            return false;

        return parameter.ContainingSymbol is not IMethodSymbol method ||
               method.ReturnsByRef || MayBeRefLike(method.ReturnType) ||
               // A function pointer's signature has no containing type.
               (!method.IsStatic && (method.ContainingType is not { } container || MayBeRefLike(container))) ||
               method.Parameters.Any(other => other.RefKind != RefKind.None && MayBeRefLike(other.Type));
    }

    private static bool MayBeRefLike(ITypeSymbol type) =>
        type.IsRefLikeType || type is ITypeParameterSymbol { AllowsRefLikeType: true };

    /// <summary>
    /// True when the member holding <paramref name="read"/> can change the receiver without a write
    /// the guarded region shows. A lambda or local function that assigns it may be called between
    /// the guard and the read. A ref to it, as a ref local, a ref return, a ref argument a ref
    /// struct can keep, an unscoped out argument the callee can keep, or a <c>__makeref</c>, can
    /// be written through under another name.
    /// </summary>
    private static bool CanChangeOutOfSight(SyntaxNode read, ISymbol receiver, SemanticModel model)
    {
        // find_async_violations only asks about reads in a method body.
        var member = read.FirstAncestorOrSelf<MemberDeclarationSyntax>()!;

        foreach (var node in member.DescendantNodes())
        {
            var changes = node switch
            {
                AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax =>
                    IsWrittenIn(node, receiver, model),
                RefExpressionSyntax reference => IsStorageOf(reference.Expression, receiver, model),
                MakeRefExpressionSyntax typedReference => IsStorageOf(typedReference.Expression, receiver, model),
                ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) =>
                    IsStorageOf(argument.Expression, receiver, model),
                // An out parameter is scoped unless it is [UnscopedRef] or its method predates
                // C# 11. An unscoped one can be returned by ref or kept in a ref struct.
                ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) =>
                    MayKeepOutRef(model.GetOperation(argument)) && IsStorageOf(argument.Expression, receiver, model),
                // A this-ref extension may keep the ref, as a ref argument may, or return it.
                _ => RefExtensionReceiver(node, model) is { } extended && IsStorageOf(extended, receiver, model),
            };

            if (changes) return true;
        }

        return false;
    }
}
