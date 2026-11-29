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
    // value of its location, are not creations.
    private static bool CreatesValue([NotNullWhen(true)] IOperation? operation, INamedTypeSymbol? interlocked)
        => WithoutConversions(operation) switch
        {
            IObjectCreationOperation or IDynamicObjectCreationOperation => true,
            IInvocationOperation invocation => !IsInterlockedExchange(invocation, interlocked),
            IAwaitOperation awaited => CreatesValue(awaited.Operation, interlocked),
            IConditionalAccessOperation access => CreatesValue(access.WhenNotNull, interlocked),
            IConditionalOperation conditional =>
                EachCreates([conditional.WhenTrue, conditional.WhenFalse], interlocked),
            ICoalesceOperation coalesce =>
                CreatesValue(coalesce.Value, interlocked)
                && (YieldsNoValue(coalesce.WhenNull) || CreatesValue(coalesce.WhenNull, interlocked)),
            ISwitchExpressionOperation switchExpression =>
                EachCreates(switchExpression.Arms.Select(arm => arm.Value), interlocked),
            _ => false,
        };

    private static bool EachCreates(IEnumerable<IOperation?> operands, INamedTypeSymbol? interlocked)
    {
        var creates = false;
        foreach (var operand in operands)
        {
            if (YieldsNoValue(operand))
                continue;
            if (!CreatesValue(operand, interlocked))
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
    // result of: `flag ? new Holder(s) : null` yields the creation as much as the creation does.
    private static (IOperation Child, IOperation? Consumer) ResultConsumerOf(IOperation operation)
    {
        var child = operation;
        while (child.Parent is { } parent)
        {
            if (parent is IConversionOperation or ICoalesceOperation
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

    // Whether `statement` runs on every path once the statement holding `start` has run. It must
    // be a later statement of the same block or switch section, or a statement of the finally
    // block of a try statement that is one, and no statement between can leave by a jump, a
    // return, a throw or a yield. A nested if, loop, catch, lambda or local function holds only
    // some paths, so a disposal there does not count. An exception thrown by an ordinary call is
    // not followed.
    private static bool RunsOnEveryPathAfter(SyntaxNode start, StatementSyntax statement)
    {
        var anchor = start.FirstAncestorOrSelf<StatementSyntax>();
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

        // Two statements with the same parent are both statements of a block or a switch section;
        // an if, a loop or a label holds only one.
        if (anchor is null || !ReferenceEquals(anchor.Parent, point.Parent))
            return false;

        var siblings = anchor.Parent is SwitchSectionSyntax section
            ? section.Statements
            : ((BlockSyntax)anchor.Parent!).Statements;
        var from = siblings.IndexOf(anchor) + 1;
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

    // Whether control can leave `statement` other than by completing it: a return, throw, goto or
    // yield in it, or a break or continue whose loop or switch is outside it. A lambda or local
    // function in it returns from itself, not from the method.
    private static bool CanLeave(StatementSyntax statement)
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

    // Whether `reference` is written to: the target of an assignment, compound assignment or
    // deconstruction, or a ref or out argument.
    private static bool IsWrite(IOperation reference)
    {
        var node = reference;
        while (node.Parent is ITupleOperation tuple)
            node = tuple;

        return node.Parent switch
        {
            IAssignmentOperation assignment => ReferenceEquals(assignment.Target, node),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false,
        };
    }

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
    // in source order. Every step goes on from a later point in the source than the one before, so
    // the walk ends even on code that does not compile, such as `Box b = new Box(b);`.
    private sealed class OwnershipAnalysis(IOperation root, SemanticModel semanticModel, INamedTypeSymbol? interlocked)
    {
        // The result for a local declared at `declarator` with a value the method created. Once
        // the local is written to again, a disposal, an exchange or a hand-off through it may be of
        // the new value, so only the rule from before, returned or stored anywhere, still counts.
        public Ownership Classify(ILocalSymbol local, SyntaxNode declarator)
        {
            var ownership = Ownership.Kept;
            var reassigned = false;
            foreach (var reference in ReferencesAfter(local, declarator))
            {
                if (IsWrite(reference))
                {
                    reassigned = true;
                    continue;
                }

                // A value passed to a constructor goes where the wrapper goes.
                if (ConsumerOf(reference).Consumer is IArgumentOperation { Parent: IObjectCreationOperation creation })
                {
                    if (!reassigned && IsOwned(creation))
                        ownership = Ownership.Transferred;
                    continue;
                }

                if (!reassigned
                    && (IsDisposedOnEveryPath(reference, declarator)
                        || IsStoredByExchange(ConsumerOf(reference).Consumer, interlocked)))
                {
                    return Ownership.Released;
                }

                if (IsDisposalAcknowledged(reference.Syntax, semanticModel))
                    return Ownership.Released;
            }

            return ownership;
        }

        // Whether what `value` yields leaves the method's hands: it is itself returned, stored
        // outside the method or disposed, or handed on to a creation, a local, an array, a
        // collection or a tuple of which that holds. Being somewhere inside a returned or stored
        // expression, as a receiver, is not enough. A local's own disposal counts only on every
        // path, see IsOwned(ILocalSymbol).
        private bool IsOwned(IOperation value)
        {
            var (child, consumer) = ResultConsumerOf(value);
            return consumer switch
            {
                IReturnOperation => true,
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
                        : IsStoredOutside(assignment.Target),
                _ => value is not ILocalReferenceOperation && DisposalOf(child, consumer) is not null,
            };
        }

        // `return Wrap(x);`, `return await Wrap(x);` or `_field = Wrap(x);`: a value passed to a
        // method whose result is returned or stored, which the method may have handed on, as the
        // rule for a local's own references has it.
        private bool IsReturnedOrStored(IInvocationOperation call)
        {
            var (child, consumer) = ResultConsumerOf(call);
            if (consumer is IAwaitOperation awaited)
                (child, consumer) = ResultConsumerOf(awaited);

            return consumer switch
            {
                IReturnOperation => true,
                IArgumentOperation { Parent: IInvocationOperation outer } => IsReturnedOrStored(outer),
                IAssignmentOperation assignment when IsStoreOf(assignment, child) =>
                    IsStoredOutside(assignment.Target),
                _ => false,
            };
        }

        // Whether the value a local holds from `start` on leaves the method: the local is a using
        // local, or, before anything is written to it again, it is disposed on every path, or its
        // value is returned, stored or handed on.
        private bool IsOwned(ILocalSymbol local, SyntaxNode start)
        {
            if (local.IsUsing)
                return true;

            foreach (var reference in ReferencesAfter(local, start))
            {
                if (IsWrite(reference))
                    return false;
                if (IsDisposedOnEveryPath(reference, start) || IsOwned(reference))
                    return true;
            }

            return false;
        }

        // A field, property, indexer or array element, or a ref or out parameter, holds the value
        // past the method. A member set in an object initializer holds it in the object created.
        private bool IsStoredOutside(IOperation target) => target switch
        {
            IMemberReferenceOperation member when IsImplicitReceiver(member.Instance) =>
                ObjectInitializedBy(member.Parent) is { } creation && IsOwned(creation),
            IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation => true,
            IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false,
        };

        // `new List<Holder> { value }`: the Add call of a collection initializer puts the value in
        // the collection being created.
        private static IObjectCreationOperation? CollectionInitialized(IInvocationOperation call)
            => IsImplicitReceiver(call.Instance) ? ObjectInitializedBy(call) : null;

        // The object being created by the object or collection initializer `element`, a member
        // assignment or an Add call, is a part of.
        private static IObjectCreationOperation? ObjectInitializedBy(IOperation? element)
            => element?.Parent is IObjectOrCollectionInitializerOperation { Parent: IObjectCreationOperation creation }
                ? creation
                : null;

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

        private IEnumerable<ILocalReferenceOperation> ReferencesAfter(ILocalSymbol local, SyntaxNode start)
            => root.Descendants()
                .OfType<ILocalReferenceOperation>()
                .Where(r => SymbolEqualityComparer.Default.Equals(r.Local, local)
                            && r.Syntax.SpanStart >= start.Span.End)
                .OrderBy(r => r.Syntax.SpanStart);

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
