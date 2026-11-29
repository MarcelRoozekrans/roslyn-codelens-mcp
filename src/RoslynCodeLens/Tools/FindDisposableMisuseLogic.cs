using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static class FindDisposableMisuseLogic
{
    private const int SnippetMaxLength = 80;

    public static FindDisposableMisuseResult Execute(LoadedSolution loaded, SymbolResolver source)
    {
        // Both exclusions are made in the projectFilter, which drops a whole compilation before any
        // of its trees are touched — never inside the loop. The scanner's dedupe is first-one-wins,
        // so a tree rejected AFTER it has claimed its dedupe slot is lost from every other
        // compilation holding it too: a linked file shared with a test project would disappear from
        // the production one, and a file in a project whose references failed to load (a real
        // MSBuildWorkspace failure mode) would disappear from the healthy project that also has it.
        //
        // Test projects are excluded by ID, not name, because a name does not identify a project —
        // two in different folders can share one, and a name-based exclusion would drop both.
        var testProjectIds = TestProjectDetector.GetTestProjectIds(loaded.Solution).ToHashSet();

        // With neither disposable interface resolvable there is nothing this tool can recognise, so
        // such a compilation is skipped in full rather than per-tree.
        var projectsWithoutDisposable = loaded.Compilations
            .Where(p => p.Value.GetTypeByMetadataName("System.IDisposable") is null
                     && p.Value.GetTypeByMetadataName("System.IAsyncDisposable") is null)
            .Select(p => p.Key)
            .ToHashSet();

        var violations = new List<DisposableMisuseViolation>();

        // Which trees to walk — once each, generated ones skipped, project attribution
        // deterministic — is SolutionScanner's job; this loop only asks what each node is.
        // Before this, every tree present in more than one compilation (a linked file, or one
        // project multi-targeted across frameworks) was walked once per compilation and its
        // violations counted that many times.
        foreach (var scan in SolutionScanner.EnumerateTrees(
                     loaded, source,
                     projectFilter: (id, _) =>
                         !testProjectIds.Contains(id) && !projectsWithoutDisposable.Contains(id)))
        {
            var projectName = scan.ProjectName;
            // At least one of these is non-null by construction — the projectFilter above dropped
            // every compilation where both were missing. Either may still be null on its own
            // (System.IAsyncDisposable does not exist on older targets), which ImplementsDisposable
            // handles per-interface.
            var idisposable = scan.Compilation.GetTypeByMetadataName("System.IDisposable");
            var iasyncDisposable = scan.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
            var interlocked = scan.Compilation.GetTypeByMetadataName("System.Threading.Interlocked");

            // The model must come from the tree's OWN compilation, which is what the scan hands
            // back; binding a tree against any other would resolve nothing.
            var semanticModel = scan.SemanticModel();

            foreach (var methodDecl in scan.Root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var methodSymbol = semanticModel.GetDeclaredSymbol(methodDecl);
                if (methodSymbol is null || methodSymbol.IsImplicitlyDeclared) continue;

                var containingMethodName = methodSymbol.ContainingType is null
                    ? methodSymbol.Name
                    : $"{methodSymbol.ContainingType.Name}.{methodSymbol.Name}";

                var body = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody;
                if (body is null) continue;

                AnalyzeBody(body, semanticModel, idisposable, iasyncDisposable, interlocked,
                    containingMethodName, projectName, violations);
            }
        }

        violations.Sort((a, b) =>
        {
            var bySeverity = ((int)a.Severity).CompareTo((int)b.Severity);
            if (bySeverity != 0) return bySeverity;
            var byPath = string.CompareOrdinal(a.FilePath, b.FilePath);
            if (byPath != 0) return byPath;
            return a.Line.CompareTo(b.Line);
        });

        var byPattern = violations
            .GroupBy(v => v.Pattern.ToString(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var bySeverity = violations
            .GroupBy(v => v.Severity.ToString(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var summary = new DisposableMisuseSummary(
            TotalViolations: violations.Count,
            ByPattern: byPattern,
            BySeverity: bySeverity);

        return new FindDisposableMisuseResult(summary, violations);
    }

    private static void AnalyzeBody(
        SyntaxNode body,
        SemanticModel semanticModel,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? interlocked,
        string containingMethodName,
        string projectName,
        List<DisposableMisuseViolation> violations)
    {
        // Pattern 1: local declaration not disposed. Only a value the method itself creates is the
        // local's to dispose; one read from an element, field or property, or a cast of an existing
        // value, belongs to whoever created it. A value handed to a wrapper that is returned,
        // stored or disposed is reported at Info, because the wrapper may have been told to leave
        // it open.
        foreach (var localDecl in body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            // Skip `using var x = ...;` declarations.
            if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None))
                continue;

            foreach (var declarator in localDecl.Declaration.Variables)
            {
                if (declarator.Initializer is null) continue;

                var typeInfo = semanticModel.GetTypeInfo(declarator.Initializer.Value);
                if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable))
                    continue;

                var value = semanticModel.GetOperation(WithoutParentheses(declarator.Initializer.Value));
                if (!CreatesValue(value, interlocked))
                    continue;

                var local = (ILocalSymbol)semanticModel.GetDeclaredSymbol(declarator)!;
                var ownership = new OwnershipAnalysis(RootOf(value), semanticModel, interlocked)
                    .Classify(local, declarator);
                if (ownership == Ownership.Released)
                    continue;

                var transferred = ownership == Ownership.Transferred;
                violations.Add(BuildViolation(
                    transferred ? DisposableMisusePattern.OwnershipTransferred : DisposableMisusePattern.DisposableNotDisposed,
                    transferred ? DisposableMisuseSeverity.Info : DisposableMisuseSeverity.Warning,
                    declarator.GetLocation(),
                    containingMethodName,
                    projectName,
                    Snippet(declarator.ToString())));
            }
        }

        AnalyzeDiscards(body, semanticModel, idisposable, iasyncDisposable, interlocked,
            containingMethodName, projectName, violations);
    }

    // Pattern 2: bare-expression-statement discard. A discarded Interlocked.Exchange or
    // CompareExchange drops the old value of its location, not a value the method created.
    private static void AnalyzeDiscards(
        SyntaxNode body,
        SemanticModel semanticModel,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? interlocked,
        string containingMethodName,
        string projectName,
        List<DisposableMisuseViolation> violations)
    {
        foreach (var stmt in body.DescendantNodes().OfType<ExpressionStatementSyntax>())
        {
            if (stmt.Expression is not (ObjectCreationExpressionSyntax or InvocationExpressionSyntax)) continue;

            var typeInfo = semanticModel.GetTypeInfo(stmt.Expression);
            if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable))
                continue;

            if (semanticModel.GetOperation(stmt.Expression) is IInvocationOperation invocation
                && IsInterlockedExchange(invocation, interlocked))
            {
                continue;
            }

            violations.Add(BuildViolation(
                DisposableMisusePattern.DisposableDiscarded,
                DisposableMisuseSeverity.Error,
                stmt.GetLocation(),
                containingMethodName,
                projectName,
                Snippet(stmt.Expression.ToString())));
        }
    }

    private static bool ImplementsDisposable(
        ITypeSymbol? type,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable)
    {
        if (type is null) return false;

        if (idisposable is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(type, idisposable)) return true;
            foreach (var iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface, idisposable)) return true;
            }
        }

        if (iasyncDisposable is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(type, iasyncDisposable)) return true;
            foreach (var iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface, iasyncDisposable)) return true;
            }
        }

        return false;
    }

    // Whether `value`, a reference to the local, sits anywhere in a returned expression or on the
    // right of an assignment to a field, property or out parameter. This is the rule from before
    // ownership was followed, kept for the local's own references, so `return Wrap(x);` still
    // counts. Walking up from the reference the semantic model bound, instead of matching an
    // identifier's text, is what keeps a same-named local in a lambda or local function from
    // acknowledging this one.
    private static bool IsDisposalAcknowledged(SyntaxNode value, SemanticModel semanticModel)
    {
        foreach (var node in value.Ancestors())
        {
            // return x;  or  return (X)x;  or  return Wrap(x);
            if (node is ReturnStatementSyntax)
                return true;

            if (node is AssignmentExpressionSyntax assignment &&
                assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                if (!assignment.Right.Span.Contains(value.Span))
                    continue;

                // LHS is `this.field` / `someInstance.field` — ownership transferred to instance.
                if (assignment.Left is MemberAccessExpressionSyntax)
                    return true;

                // LHS is a bare identifier — check if it resolves to an out/ref parameter or a field/property.
                if (assignment.Left is IdentifierNameSyntax leftId)
                {
                    var symbolInfo = semanticModel.GetSymbolInfo(leftId);
                    if (symbolInfo.Symbol is IParameterSymbol param &&
                        param.RefKind is RefKind.Out or RefKind.Ref)
                    {
                        return true;
                    }
                    if (symbolInfo.Symbol is IFieldSymbol or IPropertySymbol)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // Whether an initializer creates the value it yields, which makes the local its owner: an
    // object creation, target-typed `new()` and dynamic arguments included, or a method call,
    // factory methods and `x?.Create()` included, awaited or not. A conditional, `??` or switch
    // expression creates when every operand creates or yields no value, a null, default or throw,
    // and at least one creates. An element, field or property read, a cast or `as` of an existing
    // value, a parameter, and an Interlocked.Exchange or CompareExchange, which yields the old
    // value of its location, are not creations. What an awaited task yields is created only when
    // a call made the task: `await new ValueTask<Stream>(_field)` yields the field's value.
    private static bool CreatesValue(
        [NotNullWhen(true)] IOperation? operation, INamedTypeSymbol? interlocked, bool awaited = false)
        => WithoutConversions(operation) switch
        {
            IObjectCreationOperation or IDynamicObjectCreationOperation => !awaited,
            IInvocationOperation invocation => !IsInterlockedExchange(invocation, interlocked),
            IAwaitOperation awaitOperation => CreatesValue(awaitOperation.Operation, interlocked, awaited: true),
            IConditionalAccessOperation access => CreatesValue(access.WhenNotNull, interlocked, awaited),
            IConditionalOperation conditional =>
                EachCreates([conditional.WhenTrue, conditional.WhenFalse], interlocked, awaited),
            ICoalesceOperation coalesce =>
                CreatesValue(coalesce.Value, interlocked, awaited)
                && (YieldsNoValue(coalesce.WhenNull) || CreatesValue(coalesce.WhenNull, interlocked, awaited)),
            ISwitchExpressionOperation switchExpression =>
                EachCreates(switchExpression.Arms.Select(arm => arm.Value), interlocked, awaited),
            _ => false,
        };

    private static bool EachCreates(IEnumerable<IOperation?> operands, INamedTypeSymbol? interlocked, bool awaited)
    {
        var creates = false;
        foreach (var operand in operands)
        {
            if (YieldsNoValue(operand))
                continue;
            if (!CreatesValue(operand, interlocked, awaited))
                return false;
            creates = true;
        }

        return creates;
    }

    // A throw, a null literal or default: an operand that hands the local nothing to own.
    private static bool YieldsNoValue(IOperation? operand) => WithoutConversions(operand) switch
    {
        IThrowOperation or IDefaultValueOperation => true,
        ILiteralOperation literal => literal.ConstantValue is { HasValue: true, Value: null },
        _ => false,
    };

    private static IOperation? WithoutConversions(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;
        return operation;
    }

    // System.Threading.Interlocked.Exchange or CompareExchange, generic or typed. Both return the
    // value the location passed by ref held before the call.
    private static bool IsInterlockedExchange(IInvocationOperation invocation, INamedTypeSymbol? interlocked)
        => invocation.TargetMethod.Name is "Exchange" or "CompareExchange"
           && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, interlocked);

    // Whether `consumer` takes a value as the `value` argument of an Interlocked.Exchange or
    // CompareExchange whose location is a field, an array element or a ref or out parameter. That
    // stores it outside the method, as an assignment to the location would. The comparand is only
    // compared.
    private static bool IsStoredByExchange(IOperation? consumer, INamedTypeSymbol? interlocked)
    {
        if (consumer is not IArgumentOperation { Parameter.Ordinal: 1, Parent: IInvocationOperation invocation }
            || !IsInterlockedExchange(invocation, interlocked))
        {
            return false;
        }

        // Arguments are listed in evaluation order, so a named `location1:` need not come first.
        var location = invocation.Arguments.First(a => a.Parameter?.Ordinal == 0).Value;
        return location is IFieldReferenceOperation or IArrayElementReferenceOperation
            or IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out };
    }

    // C# binds no operation to a parenthesized expression or to the `!` of a null-forgiving one,
    // so `(new X())` and `Make()!` have to be unwrapped in syntax before they are bound. Further
    // in, both are transparent to the operation tree.
    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression)
    {
        while (true)
        {
            if (expression is ParenthesizedExpressionSyntax parenthesized)
                expression = parenthesized.Expression;
            else if (expression is PostfixUnaryExpressionSyntax postfix
                     && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                expression = postfix.Operand;
            else
                return expression;
        }
    }

    private static IOperation RootOf(IOperation operation)
    {
        while (operation.Parent is { } parent)
            operation = parent;
        return operation;
    }

    // The operation that consumes `operation`, looking through the conversions wrapped around it,
    // and the outermost of those conversions, which is the child the consumer holds.
    private static (IOperation Child, IOperation? Consumer) ConsumerOf(IOperation operation)
    {
        var child = operation;
        while (child.Parent is IConversionOperation conversion)
            child = conversion;
        return (child, child.Parent);
    }

    // As ConsumerOf, but also through the conditionals, `??` and switch arms `operation` is a
    // result of, and through an await of a task holding it: `flag ? new Holder(s) : null` and
    // `await new ValueTask<Holder>(h)` yield the value as much as the value itself does.
    private static (IOperation Child, IOperation? Consumer) ResultConsumerOf(IOperation operation)
    {
        var child = operation;
        while (child.Parent is { } parent)
        {
            if (parent is IConversionOperation or ICoalesceOperation or IAwaitOperation
                || parent is IConditionalOperation conditional && !ReferenceEquals(conditional.Condition, child))
            {
                child = parent;
            }
            else if (parent is ISwitchExpressionArmOperation arm && ReferenceEquals(arm.Value, child))
            {
                child = arm.Parent!;
            }
            else
            {
                break;
            }
        }

        return (child, child.Parent);
    }

    // using (x) { }  or  x.Dispose();  or  x?.Dispose();  or  await x.DisposeAsync();  The
    // operation that disposes `value`, held by `consumer`, or null. An invocation holds a value
    // directly only as its receiver; a value passed as an argument, `Dispose(x)` included, is held
    // by an IArgumentOperation instead. In `x?.Dispose()` the call's receiver must be the
    // conditional instance itself, so `x?.Clone().Dispose()` disposes the clone, not x.
    private static IOperation? DisposalOf(IOperation value, IOperation? consumer) => consumer switch
    {
        IUsingOperation @using when ReferenceEquals(@using.Resources, value) => @using,
        IInvocationOperation call when ReferenceEquals(call.Instance, value) && IsDisposeCall(call) => call,
        IConditionalAccessOperation access when ReferenceEquals(access.Operation, value)
            && access.WhenNotNull is IInvocationOperation { Instance: IConditionalAccessInstanceOperation } call
            && IsDisposeCall(call) => access,
        _ => null,
    };

    private static bool IsDisposeCall(IInvocationOperation call)
        => call.TargetMethod.Name is "Dispose" or "DisposeAsync";

    // Whether the local `reference` reads is disposed there, by a statement that runs on every
    // path once the statement holding `start` has run.
    private static bool IsDisposedOnEveryPath(IOperation reference, SyntaxNode start)
    {
        var (child, consumer) = ConsumerOf(reference);
        var disposal = DisposalOf(child, consumer);
        var statement = disposal is IUsingOperation ? disposal.Syntax as StatementSyntax : StatementOf(disposal);
        return statement is not null && RunsOnEveryPathAfter(start, statement);
    }

    // The statement a disposal makes up, when nothing but an await, a conversion, a call on its
    // result such as ConfigureAwait, or a `?? default` stands between the two. The body of an
    // expression-bodied lambda is an implicit statement with no statement syntax, and not one.
    private static StatementSyntax? StatementOf(IOperation? disposal)
    {
        var node = disposal;
        while (node?.Parent is { } parent)
        {
            if (parent is IExpressionStatementOperation statement)
                return statement.Syntax as ExpressionStatementSyntax;

            var passesThrough = parent is IConversionOperation or IAwaitOperation
                || parent is IInvocationOperation call && ReferenceEquals(call.Instance, node)
                || parent is ICoalesceOperation coalesce && ReferenceEquals(coalesce.Value, node);
            if (!passesThrough)
                return null;
            node = parent;
        }

        return null;
    }

    // Whether `statement` runs on every path once `start`, a declarator or an assignment, has run.
    // `start` must make up its statement, an assignment statement or a declaration whose later
    // declarators cannot leave. `statement` must be a later statement of the same block or switch
    // section, or a statement of the finally block of a try statement that is one, and no
    // statement between can leave by a jump, a return, a throw or a yield. A nested if, loop,
    // catch, lambda or local function holds only some paths, so a disposal there does not count.
    // An exception thrown by an ordinary call is not followed.
    private static bool RunsOnEveryPathAfter(SyntaxNode start, StatementSyntax statement)
    {
        var anchor = start.Parent switch
        {
            ExpressionStatementSyntax assignment => (StatementSyntax)assignment,
            VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax declaration } declarators
                when !declarators.Variables.Skip(declarators.Variables.IndexOf((VariableDeclaratorSyntax)start) + 1)
                    .Any(CanLeave) => declaration,
            _ => null,
        };
        var point = statement;
        if (statement.Parent is BlockSyntax
            {
                Parent: FinallyClauseSyntax { Parent: TryStatementSyntax tryStatement },
            } finallyBlock)
        {
            if (AnyCanLeave(finallyBlock.Statements, 0, finallyBlock.Statements.IndexOf(statement)))
                return false;
            point = tryStatement;
        }

        var siblings = anchor?.Parent switch
        {
            BlockSyntax block => block.Statements,
            SwitchSectionSyntax section => section.Statements,
            _ => default,
        };
        if (!ReferenceEquals(anchor?.Parent, point.Parent))
            return false;

        var from = siblings.IndexOf(anchor!) + 1;
        var to = siblings.IndexOf(point);
        return from <= to && !AnyCanLeave(siblings, from, to);
    }

    private static bool AnyCanLeave(SyntaxList<StatementSyntax> statements, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            if (CanLeave(statements[i]))
                return true;
        }

        return false;
    }

    // Whether control can leave `statement`, or a declarator, other than by completing it: a
    // return, throw, goto or yield in it, or a break or continue whose loop or switch is outside
    // it. A lambda or local function in it returns from itself, not from the method.
    private static bool CanLeave(SyntaxNode statement)
    {
        foreach (var node in statement.DescendantNodesAndSelf(
                     n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            if (node is ReturnStatementSyntax or ThrowStatementSyntax or ThrowExpressionSyntax
                or GotoStatementSyntax or YieldStatementSyntax)
            {
                return true;
            }

            if (node is BreakStatementSyntax or ContinueStatementSyntax
                && !statement.Span.Contains(JumpTargetOf(node)?.Span ?? node.Span))
            {
                return true;
            }
        }

        return false;
    }

    // The loop a break or continue leaves, or the switch statement a break leaves. One that has
    // none does not compile, CS0139.
    private static SyntaxNode? JumpTargetOf(SyntaxNode jump)
        => jump.FirstAncestorOrSelf<SyntaxNode, bool>(
            static (ancestor, breaks) => ancestor is WhileStatementSyntax or DoStatementSyntax
                    or ForStatementSyntax or CommonForEachStatementSyntax
                || breaks && ancestor is SwitchStatementSyntax,
            jump is BreakStatementSyntax);

    // The operation that writes to the local `reference` names: the assignment, compound
    // assignment or deconstruction it is the target of, or the call or creation it is a ref or
    // out argument of. Null when the reference only reads.
    private static IOperation? WriteOf(IOperation reference)
    {
        var node = reference;
        while (node.Parent is ITupleOperation tuple)
            node = tuple;

        return node.Parent switch
        {
            IAssignmentOperation assignment when ReferenceEquals(assignment.Target, node) => assignment,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Parent,
            _ => null,
        };
    }

    // The lambda or local function `node` is in, or null for the method body itself.
    private static SyntaxNode? FunctionOf(SyntaxNode node)
        => node.FirstAncestorOrSelf<SyntaxNode>(
            static n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);

    // A reference to a local at the point the method reaches it: a read where it starts, a write
    // where the assignment or call making it ends, so after the right-hand side and the arguments
    // it reads first. `x = new BufferedStream(x)` reads the old x, then writes the new one.
    private readonly record struct LocalReference(ILocalReferenceOperation Reference, IOperation? Write, int Position);

    private enum Ownership
    {
        // Created here and still this method's to dispose.
        Kept,

        // Handed to a creation that is returned, stored or disposed.
        Transferred,

        // Returned, stored, or disposed with using or an explicit Dispose.
        Released,
    }

    // Follows a local through one method body, matching its references by symbol and taking them
    // in the order the method reaches them. Every step goes on from a later point in the source
    // than the one before, so the walk ends even on code that does not compile, such as
    // `Box b = new Box(b);`.
    private sealed class OwnershipAnalysis(IOperation root, SemanticModel semanticModel, INamedTypeSymbol? interlocked)
    {
        // The lambda or local function the classified local is declared in, null for the method
        // body: a return from there hands the value to the caller of that function.
        private SyntaxNode? _home;

        // The result for a local declared at `declarator` with a value the method created. Once
        // the local is written to again, a disposal, an exchange or a hand-off through it may be of
        // the new value, so only the rule from before, returned or stored anywhere, still counts.
        // A write that hands the old value to a creation stored back in the local,
        // `s = new BufferedStream(s)`, keeps the link: a later release of the local releases the
        // creation, which holds the old value.
        public Ownership Classify(ILocalSymbol local, SyntaxNode declarator)
        {
            _home = FunctionOf(declarator);
            var references = ReferencesOf(local);
            var ownership = Ownership.Kept;
            var reassigned = IsWrittenOutOfOrder(local, references);
            var wrapped = false;
            foreach (var (reference, write, position) in references)
            {
                if (position <= declarator.Span.End)
                    continue;

                if (write is not null)
                {
                    if (IsWrapOfItself(write, local))
                        wrapped = true;
                    else
                        reassigned = true;
                    continue;
                }

                var proven = !reassigned && !IsOnBackEdgeOfWrite(reference, declarator, references);

                // A value passed to a constructor goes where the wrapper goes.
                if (ConsumerOf(reference).Consumer is IArgumentOperation { Parent: IObjectCreationOperation creation })
                {
                    if (proven && IsOwned(creation))
                        ownership = Ownership.Transferred;
                    continue;
                }

                if (proven
                    && (IsDisposedOnEveryPath(reference, declarator)
                        || IsStoredByExchange(ConsumerOf(reference).Consumer, interlocked)))
                {
                    return wrapped ? Ownership.Transferred : Ownership.Released;
                }

                if (IsDisposalAcknowledged(reference.Syntax, semanticModel))
                    return Ownership.Released;
            }

            return ownership;
        }

        // Whether what `value` yields leaves the method's hands: it is itself returned, stored
        // outside the method or disposed, or handed on to a creation, a local, an array, a
        // collection or a tuple of which that holds. Being somewhere inside a returned or stored
        // expression, as a receiver, is not enough, and neither is a return from a lambda or a
        // local function, which may never run. A local's own disposal counts only on every path,
        // see IsOwned(ILocalSymbol).
        private bool IsOwned(IOperation value)
        {
            var (child, consumer) = ResultConsumerOf(value);
            return consumer switch
            {
                IReturnOperation returned => IsReturnFromHome(returned),
                IArgumentOperation { Parent: IObjectCreationOperation outer } => IsOwned(outer),
                IArgumentOperation { Parent: IInvocationOperation call } argument =>
                    IsStoredByExchange(argument, interlocked)
                    || (CollectionInitialized(call) is { } collection ? IsOwned(collection) : IsReturnedOrStored(call)),
                IArrayInitializerOperation initializer => IsOwned(ArrayCreated(initializer)),
                ICollectionExpressionOperation or ITupleOperation => IsOwned(consumer),
                IVariableInitializerOperation initializer =>
                    IsOwned(DeclaredLocal(initializer), initializer.Parent!.Syntax),
                IAssignmentOperation assignment when IsStoreOf(assignment, child) =>
                    assignment.Target is ILocalReferenceOperation target
                        ? IsOwned(target.Local, assignment.Syntax)
                        : IsStoredOutside(assignment.Target, assignment.Syntax),
                _ => value is not ILocalReferenceOperation && DisposalOf(child, consumer) is not null,
            };
        }

        // `return Wrap(x);`, `return await Wrap(x);` or `_field = Wrap(x);`: a value passed to a
        // method whose result is returned or stored, which the method may have handed on, as the
        // rule for a local's own references has it. A result that cannot hold the value, void or
        // a value type such as bool, hands nothing on.
        private bool IsReturnedOrStored(IInvocationOperation call)
        {
            if (call.Type is not { SpecialType: not SpecialType.System_Void } type
                || type is INamedTypeSymbol { IsValueType: true, IsGenericType: false })
            {
                return false;
            }

            var (child, consumer) = ResultConsumerOf(call);
            return consumer switch
            {
                IReturnOperation returned => IsReturnFromHome(returned),
                IArgumentOperation { Parent: IInvocationOperation outer } => IsReturnedOrStored(outer),
                IAssignmentOperation assignment when IsStoreOf(assignment, child) =>
                    IsStoredOutside(assignment.Target, assignment.Syntax),
                _ => false,
            };
        }

        private bool IsReturnFromHome(IReturnOperation returned)
            => ReferenceEquals(FunctionOf(returned.Syntax), _home);

        // Whether the value a local holds from `start` on leaves the method: the local is a using
        // local, or, before anything is written to it again, it is disposed on every path, or its
        // value is returned, stored or handed on. A write that wraps the value in itself keeps it.
        private bool IsOwned(ILocalSymbol local, SyntaxNode start)
        {
            if (local.IsUsing)
                return true;

            var references = ReferencesOf(local);
            if (IsWrittenOutOfOrder(local, references))
                return false;

            foreach (var (reference, write, position) in references)
            {
                if (position <= start.Span.End)
                    continue;
                if (write is not null)
                {
                    if (IsWrapOfItself(write, local))
                        continue;
                    return false;
                }

                if (IsOnBackEdgeOfWrite(reference, start, references))
                    continue;
                if (IsDisposedOnEveryPath(reference, start) || IsOwned(reference))
                    return true;
            }

            return false;
        }

        // A field, property, indexer or array element, or a ref or out parameter, holds the value
        // past the method, unless what holds the member or element is a local that does not leave
        // the method itself, or a struct copied into a local or a by-value parameter. A member set
        // in an object initializer holds the value in the object created.
        private bool IsStoredOutside(IOperation target, SyntaxNode start) => target switch
        {
            IMemberReferenceOperation member when IsImplicitReceiver(member.Instance) =>
                ObjectInitializedBy(member.Parent) is { } created && IsOwned(created),
            IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation =>
                IsHeldOutside(HolderOf(target), start),
            IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false,
        };

        private bool IsHeldOutside(IOperation? holder, SyntaxNode start)
        {
            holder = WithoutConversions(holder);
            return holder switch
            {
                ILocalReferenceOperation local => !local.Local.Type.IsValueType && IsOwned(local.Local, start),
                IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.IsValueType: true } } => false,
                IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation =>
                    IsHeldOutside(HolderOf(holder), start),
                _ => true,
            };
        }

        // The instance a field or property belongs to, or the array an element is in. Null for a
        // static member.
        private static IOperation? HolderOf(IOperation location)
            => location is IArrayElementReferenceOperation element
                ? element.ArrayReference
                : ((IMemberReferenceOperation)location).Instance;

        // `new List<Holder> { value }`: the Add call of a collection initializer puts the value in
        // the collection being created.
        private static IOperation? CollectionInitialized(IInvocationOperation call)
            => IsImplicitReceiver(call.Instance) ? ObjectInitializedBy(call) : null;

        // The object `element`, a member assignment or an Add call on the implicit receiver of an
        // initializer, puts its value in: the object created, `new T { }` and dynamic arguments
        // included, the result of a `with` expression, an anonymous object, or, for a nested
        // initializer such as `Child = { Inner = value }`, the object the outer initializer is for.
        // Only an initializer or an anonymous object has an implicit receiver.
        private static IOperation? ObjectInitializedBy(IOperation? element)
        {
            var parent = element?.Parent;
            if (parent is IObjectOrCollectionInitializerOperation { Parent: IMemberInitializerOperation member })
                return ObjectInitializedBy(member);
            return parent is IObjectOrCollectionInitializerOperation initializer ? initializer.Parent : parent;
        }

        private static bool IsImplicitReceiver(IOperation? instance)
            => instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver };

        // The array whose initializer holds a value, through the nested initializers of a
        // multidimensional array.
        private static IOperation ArrayCreated(IArrayInitializerOperation initializer)
        {
            IOperation node = initializer;
            while (node.Parent is IArrayInitializerOperation outer)
                node = outer;
            return node.Parent!;
        }

        // `x = value` or `x ??= value`. Compound assignments and deconstructions store a value
        // computed from the operand, not the operand.
        private static bool IsStoreOf(IAssignmentOperation assignment, IOperation value)
            => assignment is ISimpleAssignmentOperation or ICoalesceAssignmentOperation
               && ReferenceEquals(assignment.Value, value);

        // `x = new BufferedStream(x)`: the write hands the local's old value to a creation, or a
        // chain of them, whose result it stores back in the local.
        private static bool IsWrapOfItself(IOperation write, ILocalSymbol local)
        {
            if (write is not ISimpleAssignmentOperation assignment)
                return false;

            foreach (var reference in assignment.Value.DescendantsAndSelf().OfType<ILocalReferenceOperation>())
            {
                if (SymbolEqualityComparer.Default.Equals(reference.Local, local)
                    && ConsumerOf(reference).Consumer is IArgumentOperation
                    {
                        Parent: IObjectCreationOperation creation,
                    }
                    && IsStoredBy(creation, assignment))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsStoredBy(IOperation creation, IOperation assignment)
        {
            var consumer = ResultConsumerOf(creation).Consumer;
            return consumer is IArgumentOperation { Parent: IObjectCreationOperation outer }
                ? IsStoredBy(outer, assignment)
                : ReferenceEquals(consumer, assignment);
        }

        // A write the source order cannot place: one in a lambda or local function, which may run
        // at any call, or one through a ref alias of the local, `ref var r = ref s;`.
        private static bool IsWrittenOutOfOrder(ILocalSymbol local, List<LocalReference> references)
        {
            var home = local.DeclaringSyntaxReferences.Length == 0
                ? null
                : FunctionOf(local.DeclaringSyntaxReferences[0].GetSyntax());
            foreach (var (reference, write, _) in references)
            {
                if (reference.Syntax.Parent is RefExpressionSyntax
                    || write is not null && !ReferenceEquals(FunctionOf(reference.Syntax), home))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether a loop holding `reference` but not `start` writes to the local too: from the
        // second pass on, the reference reads the value written.
        private static bool IsOnBackEdgeOfWrite(IOperation reference, SyntaxNode start, List<LocalReference> references)
        {
            for (var ancestor = reference.Syntax.Parent;
                 ancestor is not null && !ancestor.Span.Contains(start.Span);
                 ancestor = ancestor.Parent)
            {
                if (ancestor is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax
                        or CommonForEachStatementSyntax
                    && AnyWriteWithin(ancestor, references))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool AnyWriteWithin(SyntaxNode node, List<LocalReference> references)
        {
            foreach (var (reference, write, _) in references)
            {
                if (write is not null && node.Span.Contains(reference.Syntax.Span))
                    return true;
            }

            return false;
        }

        private List<LocalReference> ReferencesOf(ILocalSymbol local)
        {
            var references = new List<LocalReference>();
            foreach (var reference in root.Descendants().OfType<ILocalReferenceOperation>())
            {
                if (!SymbolEqualityComparer.Default.Equals(reference.Local, local))
                    continue;
                var write = WriteOf(reference);
                var position = write?.Syntax.Span.End ?? reference.Syntax.SpanStart;
                references.Add(new LocalReference(reference, write, position));
            }

            references.Sort(static (a, b) => a.Position.CompareTo(b.Position));
            return references;
        }

        // In C# a variable initializer always hangs off its declarator; only VB puts one on the
        // declaration, see IVariableDeclarationOperation.Initializer.
        private static ILocalSymbol DeclaredLocal(IVariableInitializerOperation initializer)
            => ((IVariableDeclaratorOperation)initializer.Parent!).Symbol;
    }

    private static string Snippet(string source)
    {
        if (source.Length <= SnippetMaxLength) return source;
        return source[..SnippetMaxLength] + "...";
    }

    private static DisposableMisuseViolation BuildViolation(
        DisposableMisusePattern pattern,
        DisposableMisuseSeverity severity,
        Location location,
        string containingMethod,
        string projectName,
        string snippet)
    {
        var span = location.GetLineSpan();
        return new DisposableMisuseViolation(
            Pattern: pattern,
            Severity: severity,
            FilePath: span.Path ?? string.Empty,
            Line: span.StartLinePosition.Line + 1,
            ContainingMethod: containingMethod,
            Project: projectName,
            Snippet: snippet);
    }
}
