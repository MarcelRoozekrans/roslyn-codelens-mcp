using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static partial class FindDisposableMisuseLogic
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

        var sites = new SiteFindings<DisposableMisuseViolation>(v => (int)v.Severity);

        // Which trees to walk — each distinct one once, generated ones skipped, project attribution
        // deterministic — is SolutionScanner's job; this loop only asks what each node is.
        // Before this, every tree present in more than one compilation (a linked file, or one
        // project multi-targeted across frameworks) was walked once per compilation and its
        // violations counted that many times. A file with `#if` still is, because its copies differ,
        // and SiteFindings reports each place once.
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
            var task = scan.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");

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

                AnalyzeBody(body, semanticModel, idisposable, iasyncDisposable, interlocked, task,
                    containingMethodName, projectName, (location, violation) => sites.Add(scan, location.SourceSpan.Start, violation));
            }
        }

        var violations = sites.ToList();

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
        INamedTypeSymbol? task,
        string containingMethodName,
        string projectName,
        Action<Location, DisposableMisuseViolation> add)
    {
        // Pattern 1: local declaration not disposed. Only a value the method itself creates is the
        // local's to dispose; one read from an element, field or property, or a cast of an existing
        // value, belongs to whoever created it. A value handed to a wrapper that is returned,
        // stored or disposed is reported at Info, because the wrapper may have been told to leave
        // it open. A value assigned to an existing local is judged on its own, from its assignment,
        // see OwnershipAnalysis.ClassifyAssigned. The references of the body's locals are indexed
        // once per operation tree, and the control-flow graphs the every-path search needs are
        // built at most once per tree.
        var indexes = new Dictionary<IOperation, (LocalReferenceIndex Index, HandOffPaths Paths)>(ReferenceEqualityComparer.Instance);
        OwnershipAnalysis AnalysisOf(IOperation operation)
        {
            var root = RootOf(operation);
            if (!indexes.TryGetValue(root, out var perRoot))
                indexes[root] = perRoot = (new LocalReferenceIndex(root), new HandOffPaths(semanticModel));
            return new OwnershipAnalysis(perRoot.Index, semanticModel, interlocked, perRoot.Paths);
        }

        void Report(Ownership ownership, SyntaxNode origin)
        {
            if (ownership == Ownership.Released)
                return;

            var transferred = ownership == Ownership.Transferred;
            add(origin.GetLocation(), BuildViolation(
                transferred ? DisposableMisusePattern.OwnershipTransferred : DisposableMisusePattern.DisposableNotDisposed,
                transferred ? DisposableMisuseSeverity.Info : DisposableMisuseSeverity.Warning,
                origin.GetLocation(),
                containingMethodName,
                projectName,
                Snippet(origin.ToString())));
        }

        foreach (var localDecl in body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            // Skip `using var x = ...;` declarations.
            if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None))
                continue;

            foreach (var declarator in localDecl.Declaration.Variables)
            {
                if (declarator.Initializer is null) continue;

                var typeInfo = semanticModel.GetTypeInfo(declarator.Initializer.Value);
                if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable, task))
                    continue;

                var value = semanticModel.GetOperation(WithoutParentheses(declarator.Initializer.Value));
                if (!CreatesValue(value, interlocked))
                    continue;

                var local = (ILocalSymbol)semanticModel.GetDeclaredSymbol(declarator)!;
                if (IsFluentCallOnExisting(local, value, semanticModel.Compilation))
                    continue;

                Report(AnalysisOf(value).Classify(local, declarator), declarator);
            }
        }

        foreach (var syntax in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            // Most assignments write a member, which the syntax or the symbol rules out before the
            // operation tree of the body is built.
            if (!syntax.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || !(syntax.Left is TupleExpressionSyntax || semanticModel.GetSymbolInfo(syntax.Left).Symbol is ILocalSymbol)
                || semanticModel.GetOperation(syntax) is not IAssignmentOperation assignment)
            {
                continue;
            }

            var assigned = LocalsAssigned(assignment.Target, assignment.Value).ToList();
            for (var i = 0; i < assigned.Count; i++)
            {
                var (local, value) = assigned[i];
                if (CreatesValue(value, interlocked)
                    && ImplementsDisposable(semanticModel.GetTypeInfo(value.Syntax).Type, idisposable, iasyncDisposable, task)
                    && !IsFluentCallOnExisting(local, value, semanticModel.Compilation))
                {
                    // `(s, s) = (new X(), new X());` writes from left to right, so the first
                    // value is lost there.
                    var replaced = assigned.Skip(i + 1).Any(later => SymbolEqualityComparer.Default.Equals(later.Local, local));
                    Report(AnalysisOf(assignment).ClassifyAssigned(local, assignment, replaced), syntax);
                }
            }
        }

        AnalyzeDiscards(body, semanticModel, idisposable, iasyncDisposable, interlocked, task,
            containingMethodName, projectName, add);
    }

    // The plain locals an assignment writes, each with the value it gets: the target of `s = value`,
    // and each element of a deconstruction into a tuple of the same shape, nested ones included,
    // as `s` in `((s, x), y) = ((new X(), 0), 0);`. In `(s, t) = Make();` the call creates the
    // tuple, and what its elements own is not known, so it gives none. A ref local names a location that may be
    // outside the method, as `slot` in `ref var slot = ref _field; slot = new X();`, so a write
    // through it is not a write of a local.
    private static IEnumerable<(ILocalSymbol Local, IOperation Value)> LocalsAssigned(IOperation target, IOperation value)
    {
        if (target is ILocalReferenceOperation { Local: { RefKind: RefKind.None } local })
            return [(local, value)];

        return target is ITupleOperation targets
               && WithoutConversions(value) is ITupleOperation values
               && values.Elements.Length == targets.Elements.Length
            ? targets.Elements.Zip(values.Elements).SelectMany(pair => LocalsAssigned(pair.First, pair.Second))
            : [];
    }

    // `b = given.WithSize(1);`: a fluent call on an existing value hands that value back, so
    // giving it to `local` creates nothing, see FluentCall. The method's source has to show it: a
    // library method that returns its receiver's type may create, as `CopyWithPrivateKey` of a
    // certificate does, and an override of a virtual method may. Those are
    // taken as fluent only in `b = b.WithSize(1);`, on the local itself.
    private static bool IsFluentCallOnExisting(ILocalSymbol local, IOperation value, Compilation compilation)
        => WithoutConversions(value) is IInvocationOperation call
           && (FluentCall.ReturnsReceiver(call, compilation, proven: true)
               || FluentCall.StartOf(call) is ILocalReferenceOperation start
                  && SymbolEqualityComparer.Default.Equals(start.Local, local)
                  && FluentCall.ReturnsReceiver(call, compilation));

    // Pattern 2: bare-expression-statement discard. A discarded Interlocked.Exchange or
    // CompareExchange drops the old value of its location, not a value the method created.
    private static void AnalyzeDiscards(
        SyntaxNode body,
        SemanticModel semanticModel,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? interlocked,
        INamedTypeSymbol? task,
        string containingMethodName,
        string projectName,
        Action<Location, DisposableMisuseViolation> add)
    {
        foreach (var stmt in body.DescendantNodes().OfType<ExpressionStatementSyntax>())
        {
            if (stmt.Expression is not (ObjectCreationExpressionSyntax or InvocationExpressionSyntax)) continue;

            var typeInfo = semanticModel.GetTypeInfo(stmt.Expression);
            if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable, task))
                continue;

            // A fluent call returns the instance it was called on, so dropping its result
            // discards nothing.
            if (stmt.Expression is InvocationExpressionSyntax discardedCall
                && FluentCall.ReturnsReceiver(discardedCall, semanticModel))
                continue;

            if (semanticModel.GetOperation(stmt.Expression) is IInvocationOperation invocation
                && IsInterlockedExchange(invocation, interlocked))
            {
                continue;
            }

            add(stmt.GetLocation(), BuildViolation(
                DisposableMisusePattern.DisposableDiscarded,
                DisposableMisuseSeverity.Error,
                stmt.GetLocation(),
                containingMethodName,
                projectName,
                Snippet(stmt.Expression.ToString())));
        }
    }

    // A null `task`, where the compilation has no Task, matches nothing.
    private static bool IsTask(ITypeSymbol type, INamedTypeSymbol? task)
    {
        // A type parameter is a task when one of its constraints is, even beside an IDisposable
        // constraint, `where T : Task, IDisposable`, or through another type parameter,
        // `where U : T`. The compiler drops the constraints that close a cycle, CS0454.
        if (type is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (IsTask(constraint, task)) return true;
            }

            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, task)) return true;
        }

        return false;
    }

    // Task implements IDisposable, but a task does not need disposing, so Task, Task<T> and any
    // type deriving from Task count as not disposable here, as CA2000 treats them.
    private static bool ImplementsDisposable(
        ITypeSymbol? type,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? task)
    {
        if (type is null) return false;
        if (IsTask(type, task)) return false;

        // A type parameter's AllInterfaces is empty: the interfaces its constraints bring are not in
        // it. So a type parameter is disposable when one of its constraint types is, and a constraint
        // that is itself a type parameter, `where U : T`, is followed the same way. The compiler
        // drops the constraints that close a cycle, CS0454, so the walk ends.
        if (type is ITypeParameterSymbol typeParameter)
        {
            return typeParameter.ConstraintTypes.Any(
                constraint => ImplementsDisposable(constraint, idisposable, iasyncDisposable, task));
        }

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

    // Whether an initializer creates the value it yields, which makes the local its owner: an
    // object creation, target-typed `new()`, `new T()` and dynamic arguments included, or a method
    // call, factory methods and `x?.Create()` included, awaited or not. A conditional, `??` or
    // switch expression creates when every operand creates or yields no value, a null, default or
    // throw, and at least one creates. An element, field or property read, a cast or `as` of an
    // existing value, a parameter, and an Interlocked.Exchange or CompareExchange, which yields
    // the old value of its location, are not creations. What an awaited task yields is created
    // when a call made the task, or when the task was made from a created value or from a task
    // that yields one: `await new ValueTask<Stream>(_field)` and `await Task.FromResult(_field)`
    // yield the field's value, with or without ConfigureAwait, and `await new
    // ValueTask<Stream>(OpenAsync())` yields what `await OpenAsync()` does.
    private static bool CreatesValue(
        [NotNullWhen(true)] IOperation? operation, INamedTypeSymbol? interlocked, bool awaited = false)
        => WithoutConversions(operation) switch
        {
            IObjectCreationOperation creation when awaited => ValueTaskSourceOf(creation) switch
            {
                ValueTaskSource.Result => CreatesValue(creation.Arguments[0].Value, interlocked),
                ValueTaskSource.Task => CreatesValue(creation.Arguments[0].Value, interlocked, awaited: true),
                _ => false,
            },
            IObjectCreationOperation or IDynamicObjectCreationOperation or ITypeParameterObjectCreationOperation => !awaited,
            IInvocationOperation invocation when awaited && IsFromResult(invocation) =>
                CreatesValue(invocation.Arguments[0].Value, interlocked),
            IInvocationOperation invocation when awaited && IsConfigureAwait(invocation) =>
                CreatesValue(invocation.Instance, interlocked, awaited: true),
            IInvocationOperation invocation => !IsInterlockedExchange(invocation, interlocked),
            IAwaitOperation awaitOperation => CreatesValue(awaitOperation.Operation, interlocked, awaited: true),
            IConditionalAccessOperation access => CreatesValue(access.WhenNotNull, interlocked, awaited),
            IConditionalOperation conditional =>
                EachCreates([conditional.WhenTrue, conditional.WhenFalse], interlocked, awaited),
            ICoalesceOperation coalesce => EachCreates([coalesce.Value, coalesce.WhenNull], interlocked, awaited),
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

    private const string TaskType = "System.Threading.Tasks.Task";
    private const string TaskOfResultType = "System.Threading.Tasks.Task`1";
    private const string ValueTaskType = "System.Threading.Tasks.ValueTask";
    private const string ValueTaskOfResultType = "System.Threading.Tasks.ValueTask`1";

    private enum ValueTaskSource
    {
        None,

        // `new ValueTask<T>(result)`, the constructor that takes the result itself.
        Result,

        // `new ValueTask<T>(task)`, the constructor that takes a Task<T> whose result it yields.
        Task,
    }

    // Which ValueTask<T> constructor `creation` calls, if any. An IValueTaskSource<T> one is None.
    private static ValueTaskSource ValueTaskSourceOf(IObjectCreationOperation creation)
    {
        if (creation.Constructor is not { OriginalDefinition.Parameters: [{ Type: var parameter }] } constructor
            || !IsDeclaredIn(constructor, creation, ValueTaskOfResultType))
        {
            return ValueTaskSource.None;
        }

        if (parameter is ITypeParameterSymbol)
            return ValueTaskSource.Result;
        return SymbolEqualityComparer.Default.Equals(
                parameter.OriginalDefinition, creation.SemanticModel!.Compilation.GetTypeByMetadataName(TaskOfResultType))
            ? ValueTaskSource.Task
            : ValueTaskSource.None;
    }

    // Task.FromResult or ValueTask.FromResult, which make a completed task of their argument.
    private static bool IsFromResult(IInvocationOperation invocation)
        => invocation.TargetMethod.Name is "FromResult"
           && IsDeclaredIn(invocation.TargetMethod, invocation, TaskType, ValueTaskType);

    // ConfigureAwait of a Task, Task<T>, ValueTask or ValueTask<T>: awaiting its result yields
    // what awaiting the task does.
    private static bool IsConfigureAwait(IInvocationOperation invocation)
        => invocation.TargetMethod.Name is "ConfigureAwait"
           && IsDeclaredIn(invocation.TargetMethod, invocation,
               TaskType, TaskOfResultType, ValueTaskType, ValueTaskOfResultType);

    // Whether `method` belongs to one of the types named, bound in the compilation of `operation`,
    // so a method of the same name on another type does not count.
    private static bool IsDeclaredIn(IMethodSymbol method, IOperation operation, params string[] typeNames)
    {
        var compilation = operation.SemanticModel!.Compilation;
        var type = method.ContainingType.OriginalDefinition;
        foreach (var typeName in typeNames)
        {
            if (SymbolEqualityComparer.Default.Equals(type, compilation.GetTypeByMetadataName(typeName)))
                return true;
        }

        return false;
    }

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

    // The operation that consumes `operation`, looking through the built-in conversions wrapped
    // around it, and the outermost of those conversions, which is the child the consumer holds.
    // A user-defined conversion calls an operator that may return another object, so it is the
    // consumer itself.
    private static (IOperation Child, IOperation? Consumer) ConsumerOf(IOperation operation)
    {
        var child = operation;
        while (child.Parent is IConversionOperation { OperatorMethod: null } conversion)
            child = conversion;
        return (child, child.Parent);
    }

    // As ConsumerOf, but also through the conditionals, `??` and switch arms `operation` is a
    // result of, and through an await of a task holding it, ConfigureAwait included: `flag ? new
    // Holder(s) : null` and `await new ValueTask<Holder>(h)` yield the value as much as the value
    // itself does.
    private static (IOperation Child, IOperation? Consumer) ResultConsumerOf(IOperation operation)
    {
        var child = operation;
        while (child.Parent is { } parent)
        {
            if (parent is IConversionOperation { OperatorMethod: null } or ICoalesceOperation or IAwaitOperation
                || parent is IConditionalOperation conditional && !ReferenceEquals(conditional.Condition, child)
                || parent is IInvocationOperation call && ReferenceEquals(call.Instance, child) && IsConfigureAwait(call))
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
    // by an IArgumentOperation instead, and counts only as the source of a ConfigureAwait that
    // an `await using` disposes. In `x?.Dispose()` the call's receiver must be the conditional
    // instance itself, so `x?.Clone().Dispose()` disposes the clone, not x.
    private static IOperation? DisposalOf(IOperation value, IOperation? consumer) => consumer switch
    {
        IUsingOperation or IVariableInitializerOperation => UsingOf(value, consumer),
        IArgumentOperation { Parameter.Ordinal: 0, Parent: IInvocationOperation call } when IsConfigureAwaitOfAsyncDisposable(call) =>
            UsingOf(ConsumerOf(call)),
        IInvocationOperation call when ReferenceEquals(call.Instance, value) && IsDisposeCall(call) => call,
        IConditionalAccessOperation access when ReferenceEquals(access.Operation, value)
            && access.WhenNotNull is IInvocationOperation { Instance: IConditionalAccessInstanceOperation } call
            && IsDisposeCall(call) => access,
        _ => null,
    };

    private static bool IsDisposeCall(IInvocationOperation call)
        => call.TargetMethod.Name is "Dispose" or "DisposeAsync";

    // `x.ConfigureAwait(false)` of an IAsyncDisposable, TaskAsyncEnumerableExtensions'
    // extension: the ConfiguredAsyncDisposable it makes disposes `x` when it is disposed. The
    // IAsyncEnumerable<T> overload and look-alikes on other types do not count.
    private static bool IsConfigureAwaitOfAsyncDisposable(IInvocationOperation call)
        => call.TargetMethod is { Name: "ConfigureAwait", Parameters: [{ Type: var source }, ..] } method
           && IsDeclaredIn(method, call, "System.Threading.Tasks.TaskAsyncEnumerableExtensions")
           && SymbolEqualityComparer.Default.Equals(source, call.SemanticModel!.Compilation.GetTypeByMetadataName("System.IAsyncDisposable"));

    // The using that disposes `value`, held by `consumer`: a using statement whose resource it
    // is, `using (x)`, or one that declares a local it initializes, `using (var y = x)`, or a
    // using declaration, `using var y = x;`, `await using` included. Null for anything else.
    private static IOperation? UsingOf(IOperation value, IOperation? consumer) => consumer switch
    {
        IUsingOperation @using when ReferenceEquals(@using.Resources, value) => @using,
        IVariableInitializerOperation
        {
            Parent: IVariableDeclaratorOperation { Parent.Parent.Parent: (IUsingOperation or IUsingDeclarationOperation) and var @using },
        } => @using,
        _ => null,
    };

    private static IOperation? UsingOf((IOperation Child, IOperation? Consumer) consumed)
        => UsingOf(consumed.Child, consumed.Consumer);

    // Whether the local `reference` reads is disposed there, by a statement that runs on every
    // path once the statement holding `start` has run.
    private static bool IsDisposedOnEveryPath(IOperation reference, SyntaxNode start)
        => DisposalStatementOf(reference) is { } statement && RunsOnEveryPathAfter(start, statement);

    // The statement that disposes the value `reference` reads, or null when it does not. A
    // disposal under a null check of the same variable alone, see NullGuardOf, or one branch of
    // an if whose other branch disposes it too, see EitherBranchOf, is its `if` statement.
    private static StatementSyntax? DisposalStatementOf(IOperation reference) => DisposalStatementOf(reference, within: null);

    // As above, but never wider than `within`, when given.
    private static StatementSyntax? DisposalStatementOf(IOperation reference, StatementSyntax? within)
    {
        var (child, consumer) = ConsumerOf(reference);
        var disposal = DisposalOf(child, consumer);
        var statement = disposal is IUsingOperation or IUsingDeclarationOperation ? disposal.Syntax as StatementSyntax : StatementOf(disposal);
        while (statement is not null
               && (NullGuardOf(statement, reference) ?? EitherBranchOf(statement, reference, within)) is { } wider
               && IsWithin(wider, within))
        {
            statement = wider;
        }

        return statement;
    }

    // The `if` statement with an else that has `statement` alone, braced or not, as one branch,
    // when the other branch is, the same way, a disposal of the plain local or parameter that
    // `reference` reads. Each path through the `if` then disposes the value.
    private static bool IsWithin(SyntaxNode node, StatementSyntax? within)
        => within is null || within.Span.Contains(node.Span);

    // Only an `if` inside `within` is looked at, so each branch is checked within itself.
    private static IfStatementSyntax? EitherBranchOf(StatementSyntax statement, IOperation reference, StatementSyntax? within)
    {
        var branch = statement.Parent is BlockSyntax { Statements.Count: 1 } block ? block : statement;
        var (guard, isThen) = branch.Parent switch
        {
            IfStatementSyntax { Else: not null } thenOf when ReferenceEquals(thenOf.Statement, branch) => (thenOf, true),
            ElseClauseSyntax { Parent: IfStatementSyntax elseOf } => (elseOf, false),
            _ => (null, false),
        };
        if (guard is null || !IsWithin(guard, within))
            return null;

        var other = isThen ? guard.Else!.Statement : guard.Statement;
        var otherStatement = other is BlockSyntax { Statements.Count: 1 } otherBlock ? otherBlock.Statements[0] : other;
        for (var node = reference.Parent; node is not null; node = node.Parent)
        {
            if (node is not IConditionalOperation conditional || !ReferenceEquals(conditional.Syntax, guard))
                continue;

            var otherOperation = isThen ? conditional.WhenFalse : conditional.WhenTrue;
            return otherOperation is not null
                   && otherOperation.Descendants().Any(read => read is ILocalReferenceOperation or IParameterReferenceOperation
                       && ReadsSameVariable(read, reference)
                       && ReferenceEquals(DisposalStatementOf(read, otherStatement), otherStatement))
                ? guard
                : null;
        }

        return null;
    }

    // The `if` statement around `statement` when it has no else, its branch is `statement` alone,
    // braced or not, and its condition is `x != null`, `null != x`, `x is not null` or `x is { }`
    // on the plain local or parameter that `reference` reads. Only the null path skips the
    // disposal, and that path holds nothing to dispose, so the `if` disposes the value.
    private static IfStatementSyntax? NullGuardOf(StatementSyntax statement, IOperation reference)
    {
        var branch = statement.Parent is BlockSyntax { Statements.Count: 1 } block ? block : statement;
        if (branch.Parent is not IfStatementSyntax { Else: null } guard || !ReferenceEquals(guard.Statement, branch))
            return null;

        for (var node = reference.Parent; node is not null; node = node.Parent)
        {
            if (node is IConditionalOperation conditional && ReferenceEquals(conditional.Syntax, guard))
                return IsNotNullCheckOf(conditional.Condition, reference) ? guard : null;
        }

        return null;
    }

    private static bool IsNotNullCheckOf(IOperation condition, IOperation reference) => condition switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison =>
            IsNullLiteral(comparison.RightOperand) && ReadsSameVariable(comparison.LeftOperand, reference)
            || IsNullLiteral(comparison.LeftOperand) && ReadsSameVariable(comparison.RightOperand, reference),
        IIsPatternOperation test => ReadsSameVariable(test.Value, reference) && test.Pattern switch
        {
            INegatedPatternOperation { Pattern: IConstantPatternOperation constant } => IsNullLiteral(constant.Value),
            IRecursivePatternOperation { DeclaredSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } empty =>
                SymbolEqualityComparer.Default.Equals(empty.MatchedType, empty.InputType),
            _ => false,
        },
        _ => false,
    };

    private static bool IsNullLiteral(IOperation operand)
        => WithoutBuiltInConversions(operand) is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } };

    private static bool ReadsSameVariable(IOperation operand, IOperation reference) => (WithoutBuiltInConversions(operand), reference) switch
    {
        (ILocalReferenceOperation read, ILocalReferenceOperation local) => SymbolEqualityComparer.Default.Equals(read.Local, local.Local),
        (IParameterReferenceOperation read, IParameterReferenceOperation parameter) =>
            SymbolEqualityComparer.Default.Equals(read.Parameter, parameter.Parameter),
        _ => false,
    };

    // Whether every conversion from `operation` out to `outermost` is an implicit identity or
    // reference conversion, which keeps a value null exactly when it was null. An `as` or a
    // downcast can turn a value of another type into null, or throw.
    private static bool IsNullPreserving(IOperation operation, IOperation outermost)
    {
        for (var node = operation; !ReferenceEquals(node, outermost); node = node.Parent!)
        {
            if (node.Parent is IConversionOperation { Conversion: var conversion }
                && !(conversion.IsImplicit && (conversion.IsIdentity || conversion.IsReference)))
            {
                return false;
            }
        }

        return true;
    }

    private static IOperation WithoutBuiltInConversions(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
            operation = conversion.Operand;
        return operation;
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
        return RunsOnEveryPathAfterStatement(anchor, statement);
    }

    // Whether `statement` is a later statement of the block or switch section of `anchor`, or a
    // statement of the finally block of a try statement that is one, with no statement between
    // that can leave.
    private static bool RunsOnEveryPathAfterStatement(StatementSyntax? anchor, StatementSyntax statement)
    {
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
    // out argument of, a dynamic call or creation included. Null when the reference only reads.
    private static IOperation? WriteOf(IOperation reference)
    {
        var node = reference;
        while (node.Parent is ITupleOperation tuple)
            node = tuple;

        return node.Parent switch
        {
            IAssignmentOperation assignment when ReferenceEquals(assignment.Target, node) => assignment,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Parent,
            (IDynamicInvocationOperation or IDynamicObjectCreationOperation) and var call
                when DynamicArgumentRefKind(call, node) is RefKind.Ref or RefKind.Out => call,
            _ => null,
        };
    }

    // The ref kind `node` is passed with to a dynamic call or creation, or null when the call
    // passes nothing by ref or out, or when `node` is not one of its arguments: a dynamic local
    // that is itself invoked, `d()`, is the call's target, and is only read.
    private static RefKind? DynamicArgumentRefKind(IOperation call, IOperation node) => call switch
    {
        IDynamicInvocationOperation invocation when invocation.Arguments.IndexOf(node) is >= 0 and var index =>
            invocation.GetArgumentRefKind(index),
        IDynamicObjectCreationOperation creation => creation.GetArgumentRefKind(creation.Arguments.IndexOf(node)),
        _ => null,
    };

    // The lambda, query clause or local function `operation` is in, or null for the method body
    // itself. A query clause is a lambda with no lambda syntax, so the function is found in the
    // operation tree, not the syntax.
    private static IMethodSymbol? FunctionOf(IOperation operation)
    {
        for (var node = operation.Parent; node is not null; node = node.Parent)
        {
            if (node is IAnonymousFunctionOperation lambda)
                return lambda.Symbol;
            if (node is ILocalFunctionOperation function)
                return function.Symbol;
        }

        return null;
    }

    // The lambda or local function a local is declared in, or null for the method body.
    private static IMethodSymbol? HomeOf(ILocalSymbol local)
        => local.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } function
            ? function
            : null;

    private static bool IsInHome(IOperation operation, ILocalSymbol local)
        => SymbolEqualityComparer.Default.Equals(FunctionOf(operation), HomeOf(local));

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

    // The references to every local of one method body, matched by symbol and sorted in the order
    // the method reaches them. The body is walked once, on the first lookup, and the index is
    // shared by every local the body classifies.
    private sealed class LocalReferenceIndex(IOperation root)
    {
        private Dictionary<ILocalSymbol, List<LocalReference>>? _byLocal;

        public IOperation Root => root;

        public List<LocalReference> ReferencesOf(ILocalSymbol local)
        {
            _byLocal ??= Build(root);
            if (!_byLocal.TryGetValue(local, out var references))
                _byLocal[local] = references = [];
            return references;
        }

        private static Dictionary<ILocalSymbol, List<LocalReference>> Build(IOperation root)
        {
            var byLocal = new Dictionary<ILocalSymbol, List<LocalReference>>(SymbolEqualityComparer.Default);
            foreach (var reference in root.Descendants().OfType<ILocalReferenceOperation>())
            {
                if (!byLocal.TryGetValue(reference.Local, out var references))
                    byLocal[reference.Local] = references = [];
                var write = WriteOf(reference);
                var position = write?.Syntax.Span.End ?? reference.Syntax.SpanStart;
                references.Add(new LocalReference(reference, write, position));
            }

            foreach (var references in byLocal.Values)
                references.Sort(static (a, b) => a.Position.CompareTo(b.Position));
            return byLocal;
        }
    }

    // Follows a local through one method body, matching its references by symbol and taking them
    // in the order the method reaches them, from the body's shared index. Whether a local's value
    // leaves from a given point is worked out once per classification: a store through a local
    // goes back to where the local got its value, so locals that hold each other would otherwise
    // be followed in a circle. One already being worked out counts as not leaving.
    private sealed partial class OwnershipAnalysis(
        LocalReferenceIndex index, SemanticModel semanticModel, INamedTypeSymbol? interlocked, HandOffPaths paths)
    {
        // The lambda or local function the classified local is declared in, null for the method
        // body: a return from there hands the value to the caller of that function.
        private IMethodSymbol? _home;

        // The lambda or local function the classified assignment is in, or `_home` for a
        // declaration: a return from there hands the value on as well.
        private IMethodSymbol? _origin;

        private readonly Dictionary<ILocalSymbol, Dictionary<(SyntaxNode Start, bool EveryPath), bool>> _owned =
            new(SymbolEqualityComparer.Default);

        // The result for a local declared at `declarator` with a value the method created. A value
        // disposed on every path by a statement the source order places, see
        // IsDisposedOnEveryPathFrom, is released without further search. Otherwise, when a
        // reference returns, stores or hands the value on, the control-flow graph decides: the
        // value is released only when every normal path from the declaration passes a release
        // while a place that holds the value still holds it, see MarksOf. A path that passes
        // only a wrapper hand-off, or a release of a place that holds a wrapper of the value, as
        // `s` after `s = new BufferedStream(s)`, makes it transferred, and a path that passes
        // neither keeps it, so `if (keep) _s = s;` is reported. With no hand-off, or when the
        // graph cannot place the declaration or a mark, the source order decides, see
        // ClassifyInSourceOrder.
        public Ownership Classify(ILocalSymbol local, SyntaxNode declarator)
        {
            _home = _origin = HomeOf(local);
            return OwnershipOf(PathOutcomeFrom(local, declarator)) ?? ClassifyInSourceOrder(local, declarator);
        }

        // As Classify, for a value the method creates and assigns to an existing local. The value
        // is often released outside the block of its assignment, as in `if (k) s = new X();
        // s?.Dispose();`, which the source order cannot follow, so the graph always decides, see
        // PathOutcomeFrom. An assignment that never runs, as in `while (false) { s = new X(); }`,
        // creates nothing. One that is itself disposed, returned, stored or handed on, `using (s =
        // new X())`, `_s = s = new X();` or `_pair = (s, t) = (new X(), new X());`, releases the
        // value there. With `replaced`, the assignment itself writes the local again, so the local
        // no longer holds the value.
        //
        // A lambda made before the assignment reads the local when it runs, so in `_act = () =>
        // s?.Dispose(); s = new X();` it releases the value the local holds in the end, not one
        // that a later write or a later pass of a loop replaces. It counts when every path to the
        // assignment makes such a lambda.
        //
        // Where the graph gives no answer, the source order would report a value released in
        // another block or function, `Run(() => { s = new X(); }); s?.Dispose();`, so there a
        // release the value may reach is enough, see IsReleasedSomewhere.
        public Ownership ClassifyAssigned(ILocalSymbol local, IAssignmentOperation assignment, bool replaced)
        {
            _home = HomeOf(local);
            _origin = FunctionOf(assignment);
            if (paths.IsReachable(local.ContainingSymbol, assignment.Syntax) == false)
                return Ownership.Released;
            if (ResultConsumerOf(assignment).Consumer is IArgumentOperation { Parent: IObjectCreationOperation creation } && IsOwned(creation))
                return Ownership.Transferred;
            if (IsOwned(assignment) && !(assignment is IDeconstructionAssignmentOperation && MayLoseElement(assignment)))
                return Ownership.Released;
            if (replaced)
                return Ownership.Kept;

            var delegates = ReferencesOf(local)
                .Where(r => r.Position < assignment.Syntax.SpanStart && IsReleasedByDelegate(r.Reference, local, assignment.Syntax, madeBefore: true))
                .Select(r => EnclosingLambda(r.Reference)!.Syntax)
                .ToList();
            var releasedAtExit = delegates.Count > 0
                && paths.RunsOneBefore(local.ContainingSymbol, delegates, assignment.Syntax) == true;
            if (OwnershipOf(PathOutcomeFrom(local, assignment.Syntax, graphDecides: true, releasedAtExit)) is { } decided)
                return decided;
            var ownership = ClassifyInSourceOrder(local, assignment.Syntax);
            return ownership == Ownership.Kept && IsReleasedSomewhere(local, assignment) ? Ownership.Released : ownership;
        }

        // Whether the tuple `result` goes into a local that may not keep every element: an element
        // is written, as in `pair.Item1 = null`, or the tuple is copied to another local, where the
        // same can happen. That the local is returned or stored proves nothing for one element then.
        private bool MayLoseElement(IOperation result)
            => TargetOf(result, wrapped: false) is { } held
               && ReferencesOf(held.Local).Exists(r => VisibleChangeAt(r.Reference) is not null
                                                       || r.Write is null && TargetOf(r.Reference, wrapped: false) is not null);

        private static Ownership? OwnershipOf(PathOutcome? outcome) => outcome switch
        {
            null => null,
            PathOutcome.Leaked => Ownership.Kept,
            PathOutcome.Transferred => Ownership.Transferred,
            _ => Ownership.Released,
        };

        // Whether some reference that may read the value `assignment` gives the local disposes it
        // or hands it on: one after it, one in a loop around both, or any when either is in a
        // lambda or local function other than the local's own, which may run at any call.
        private bool IsReleasedSomewhere(ILocalSymbol local, IAssignmentOperation assignment)
        {
            var start = assignment.Syntax;
            var inHome = IsInHome(assignment, local);
            return ReferencesOf(local).Exists(r => r.Write is null
                && (r.Position > start.Span.End || !inHome || !IsInHome(r.Reference, local) || IsInLoopAround(r.Reference.Syntax, start))
                && (UsesAsDisposal(r.Reference) || ReleaseOf(r.Reference, local, start) is not null));
        }

        private static bool UsesAsDisposal(IOperation reference)
        {
            var (child, consumer) = ConsumerOf(reference);
            return DisposalOf(child, consumer) is not null;
        }

        // The worst outcome over the normal paths from `start` for the value the local holds
        // there, or null when the source order decides: the value is disposed on every path by a
        // statement the source order places, see IsDisposedOnEveryPathFrom, no reference hands
        // it on and none is read on a later pass of a loop that writes the local, see
        // IsReadOnLaterPass, or the graph cannot place `start` or a mark. With `graphDecides`, the
        // graph answers without a hand-off too, see ClassifyAssigned.
        private PathOutcome? PathOutcomeFrom(ILocalSymbol local, SyntaxNode start, bool graphDecides = false, bool releasedAtExit = false)
        {
            if (IsDisposedOnEveryPathFrom(local, start)
                || MarksOf(local, start) is not { } marks
                || !(marks.HasHandOff || graphDecides || IsReadOnLaterPass(local, start)))
            {
                return null;
            }

            return paths.WorstPath(local, start, marks.Marks, marks.Places, releasedAtExit);
        }

        // Whether a reference of the local is read on a later pass of a loop, which only the graph
        // tells apart from a read of the value at `start`: one after `start` in a loop that writes
        // the local and does not hold `start`, see IsInLoopWritingLocal, or one before an
        // assignment `start` in a loop that holds it, which reads the value on the next pass. In
        // `var current = new X(); for (...) { var previous = current; current = new X();
        // previous.Dispose(); } current.Dispose();` nothing hands the value on, but the source
        // order would take `previous.Dispose()` for a release of a later value only, and
        // `var previous = current` reads the value of `current = new X()` from the pass before.
        private bool IsReadOnLaterPass(ILocalSymbol local, SyntaxNode start)
        {
            var references = ReferencesOf(local);
            return references.Exists(r => r.Position > start.Span.End
                ? IsInLoopWritingLocal(r.Reference.Syntax, start, references)
                : r.Position < start.SpanStart && IsInLoopAround(r.Reference.Syntax, start));
        }

        // Whether a loop holds both `reference` and `start`.
        private static bool IsInLoopAround(SyntaxNode reference, SyntaxNode start)
            => start.Ancestors().Any(a => a is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax
                                          && a.Span.Contains(reference.Span));

        // The answer from the source order alone: whether a reference to the value, before
        // anything is written to the local again, disposes it on every path, hands it to a
        // creation, or returns, stores or hands it on itself, see IsOwned(IOperation). A scalar
        // computed from it, `return s.Length`, and a return from a lambda or local function hand
        // nothing on. Once the local is written to again, a reference may be of the new value, so
        // none counts. A write that hands the old value to a creation stored back in the local,
        // `s = new BufferedStream(s)`, keeps the link: a later release of the local releases the
        // creation, which holds the old value.
        private Ownership ClassifyInSourceOrder(ILocalSymbol local, SyntaxNode declarator)
        {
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

                if (IsInDroppingWriteOfItself(reference, local))
                    continue;

                var proven = !reassigned && !IsInLoopWritingLocal(reference.Syntax, declarator, references);

                // A value passed to a constructor goes where the wrapper goes.
                if (ResultConsumerOf(reference).Consumer is IArgumentOperation { Parent: IObjectCreationOperation creation })
                {
                    if (proven && IsOwned(creation))
                        ownership = Ownership.Transferred;
                    continue;
                }

                if (proven
                    && (IsDisposedOnEveryPath(reference, declarator) || IsOwned(reference)
                        || IsReleasedByDelegate(reference, local, declarator)))
                {
                    return wrapped ? Ownership.Transferred : Ownership.Released;
                }
            }

            return ownership;
        }

        // Whether a reference after `start` that the source order proves reads the value from
        // `start`, before any write that replaces it, disposes it on every path, see
        // IsDisposedOnEveryPath. That is proven without the graph, so the source order's answer
        // stands. A local read on a later pass of a loop that writes it is left to the graph, see
        // IsReadOnLaterPass.
        private bool IsDisposedOnEveryPathFrom(ILocalSymbol local, SyntaxNode start)
        {
            var references = ReferencesOf(local);
            if (IsWrittenOutOfOrder(local, references) || IsReadOnLaterPass(local, start))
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

                if (!IsInDroppingWriteOfItself(reference, local) && IsDisposedOnEveryPath(reference, start))
                {
                    return true;
                }
            }

            return false;
        }

        // The marks for the path search from `start`, whether any release among them is a
        // hand-off rather than a disposal, and the places the search tracks, see PlacesOf.
        private readonly record struct LocalMarks(List<PathMark> Marks, bool HasHandOff, PlaceMap Places);

        // The local that what `value` yields goes into, and where it gets it: the declarator or
        // the assignment. It follows the steps IsOwned(IOperation) and IsReturnedOrStored take to
        // a local, as the value itself or through a call or user-defined conversion whose result
        // can hold it, and `Wrapped` is set once a constructor takes it on the way. `Contained`
        // is set once an array, collection or tuple takes it, and `Container` is the outermost
        // such creation on the way that is not a value, see ContainerTargetOf. `ThroughCall` is set once a call or
        // a user-defined conversion was on the way, whose result may be another object.
        private readonly record struct LocalTarget(
            ILocalSymbol Local, SyntaxNode Start, bool Wrapped, bool Contained = false, IOperation? Container = null, bool ThroughCall = false);

        // The events on the places that hold the local's value from `start` on, as marks for the
        // path search, see PlacesOf, or null when the source order decides: the local is written
        // where the source order cannot place it, see IsWrittenOutOfOrder, or the places do not
        // fit a mask. A release is a disposal of a place local in its own function, see
        // DisposalOf, a return, store or hand-on, see IsOwned(IOperation), or a delegate that
        // takes the value along. A constructor argument whose creation is owned is a wrapper
        // hand-off.
        //
        // A value that goes into another local of the same function is not reduced to whether
        // that local's value leaves: the other local is a place, and each path is judged by the
        // releases on it while the places hold the value. In `var t = s; if (k) _f = t; else
        // s.Dispose();` one path stores and the other disposes, so `s` is released.
        //
        // The graph's order supersedes the source order, so every reference of every place is a
        // mark, wherever it is in source order. A reference after a write in source order reads
        // the declared value on a path that skips the write, as the disposal in `if (k) {
        // _s = s; s = null; } finally { s?.Dispose(); }` does. A reference in a loop that writes
        // the local reads the declared value on the first pass and a later value on the next,
        // which the search tells apart: reaching the origin again clears place 0, see
        // HandOffPaths.
        private LocalMarks? MarksOf(ILocalSymbol local, SyntaxNode start)
            => IsWrittenOutOfOrder(local, ReferencesOf(local)) ? null : PlacesOf(local, start);

        // Through a conditional, `??` or switch arm the value may not be what the local gets, so
        // the local's releases do not count on every path into it, and the chain is not followed.
        // An array, collection or tuple that holds the value is followed as IsOwned(IOperation)
        // follows it, so in `var items = new[] { s }; if (k) _items = items; else s.Dispose();`
        // the store and the disposal cover one path each.
        //
        // With `heldValue`, `value` is known not to be null, so `s ?? other` yields it.
        private LocalTarget? TargetOf(IOperation value, bool wrapped, bool heldValue = false)
        {
            var (child, consumer) = ResultConsumerOf(value);
            if (IsArmOnTheWay(value, child, heldValue))
                return null;

            return consumer switch
            {
                IArgumentOperation { Parent: IObjectCreationOperation outer } => TargetOf(outer, wrapped: true),
                IArgumentOperation { Parent: IInvocationOperation call }
                    when !IsInterlockedExchange(call, interlocked) && CollectionInitialized(call) is { } collection =>
                    ContainerTargetOf(collection, wrapped),
                IArgumentOperation { Parent: IInvocationOperation call } when !IsInterlockedExchange(call, interlocked) =>
                    ResultTargetOf(call, wrapped),
                IArrayInitializerOperation initializer => ContainerTargetOf(ArrayCreated(initializer), wrapped),
                ICollectionExpressionOperation or ITupleOperation => ContainerTargetOf(consumer, wrapped),
                IConversionOperation { OperatorMethod: not null } conversion => ResultTargetOf(conversion, wrapped),
                IInvocationOperation call when ReferenceEquals(call.Instance, child) && ReturnsReceiverType(call) =>
                    ResultTargetOf(call, wrapped),
                _ => LocalTargetOf(child, consumer, wrapped),
            };
        }

        // As TargetOf for an array, collection or tuple that holds the value. `Container` is the
        // outermost one that is not a value: in `var pair = (new[] { s }, 0);` the array, which a
        // copy of `pair` still shares.
        private LocalTarget? ContainerTargetOf(IOperation container, bool wrapped)
            => TargetOf(container, wrapped) is { } held
                ? held with { Contained = true, Container = held.Container ?? (container.Type is { IsValueType: false } ? container : null) }
                : null;

        // Known limit: a change the method cannot see, inside another call such as
        // `Mutate(items)`, a call on it that is not known to mutate, or a lambda or local function
        // that captures it, is not looked for. A release of the container still counts then, so
        // such a leak goes unreported, as it did before the path search. Dropping the container
        // as a place there would judge it alone, which reports correct store-or-dispose code
        // such as `Touch(items); if (keep) _items = items; else s.Dispose();`.
        //
        // The node that visibly changes the contents of the container `reference` reads, or null.
        // `Depth` counts the element reads the change goes through, see ElementReadOf: 1 in
        // `outer[0][0] = null`, `Array.Clear(outer[0])` or `outer[0].Item1 = null`, which change
        // an array, collection or tuple inside the container rather than the container itself.
        private static (SyntaxNode Node, int Depth)? VisibleChangeAt(ILocalReferenceOperation reference)
        {
            var (child, consumer) = ConsumerOf(reference);
            // A `ref readonly` alias cannot replace the container, but one of a reference type,
            // such as an array or a list, can still change its contents through it.
            if (reference.Syntax.Parent is RefExpressionSyntax refExpression
                && (!IsReadOnlyRef(refExpression) || reference.Type is not { IsValueType: true }))
            {
                return (refExpression, 0);
            }

            for (var depth = 0; ; depth++)
            {
                if (ChangeAt(child, consumer) is { } change)
                    return (change, depth);
                if (ElementReadOf(child, consumer) is not { } element)
                    return null;
                (child, consumer) = ConsumerOf(element);
            }
        }

        // The node where `consumer` visibly changes the contents of `child`, or null.
        private static SyntaxNode? ChangeAt(IOperation child, IOperation? consumer) => consumer switch
        {
            IArrayElementReferenceOperation element when ReferenceEquals(element.ArrayReference, child) && IsWrittenThrough(element) =>
                element.Parent!.Syntax,
            IMemberReferenceOperation member when ReferenceEquals(member.Instance, child) && IsWrittenThrough(member) =>
                member.Parent!.Syntax,
            // An `out` argument replaces what the local refers to, and leaves the old contents.
            IArgumentOperation { Parameter.RefKind: RefKind.Ref } argument => argument.Parent!.Syntax,
            IArgumentOperation { Parent: IInvocationOperation call } argument when IsKnownMutation(call, argument.Parameter) => call.Syntax,
            IInvocationOperation call when ReferenceEquals(call.Instance, child) && IsKnownMutation(call, null) => call.Syntax,
            _ => null,
        };

        // The read of an element of `child` that `consumer` is, when that element can itself hold
        // the value in its contents: an array element, an indexer result or a tuple element that
        // is an array, a collection or a tuple, as read or after a built-in conversion such as
        // `(Stream?[])outer[0]` of an `object[]`. An element that is the value, `items[0]` of a
        // `Stream[]`, is not one: `items[0].Position = 0` changes the stream, not the array.
        private static IOperation? ElementReadOf(IOperation child, IOperation? consumer)
        {
            var element = consumer switch
            {
                IArrayElementReferenceOperation read when ReferenceEquals(read.ArrayReference, child) => read,
                IPropertyReferenceOperation { Property.IsIndexer: true } read when ReferenceEquals(read.Instance, child) => read,
                IFieldReferenceOperation read when ReferenceEquals(read.Instance, child) && child.Type is { IsTupleType: true } => read,
                _ => (IOperation?)null,
            };
            return element is not null && (CanContain(element.Type) || CanContain(ConsumerOf(element).Child.Type)) ? element : null;
        }

        // Whether a value of `type` can hold another value in its contents: an array, a tuple, or
        // an enumerable other than a string.
        private static bool CanContain(ITypeSymbol? type) => type switch
        {
            null or { SpecialType: SpecialType.System_String } => false,
            IArrayTypeSymbol or { IsTupleType: true } => true,
            _ => type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable),
        };

        // Whether `call` can drop or overwrite an element of the collection it gets as its
        // receiver, or as the argument for `parameter`: a removing method of a collection or
        // set, `Fill`, `Resize`, Array's `Clear`, `Fill`, `Resize`, `Copy` or `ConstrainedCopy`
        // into it, `CopyTo` into it, or a call that gives a span or memory over it, such as
        // `AsSpan` or `CollectionsMarshal.AsSpan`. A call that only adds or reorders, as `Add`,
        // `Insert` or `Sort` do, keeps the value in it. A queue or stack cannot be built by an
        // initializer or collection expression, so `Dequeue` and `Pop` are not listed.
        private static bool IsKnownMutation(IInvocationOperation call, IParameterSymbol? parameter)
        {
            var method = call.TargetMethod;
            var asReceiver = parameter is null || method.IsExtensionMethod && parameter.Ordinal == 0;
            if (method.ReturnType.OriginalDefinition is INamedTypeSymbol { Name: "Span" or "Memory", ContainingNamespace.Name: "System" })
                return asReceiver || method.ContainingType.Name is "CollectionsMarshal";
            if (!asReceiver)
            {
                return method.Name is "CopyTo"
                       || method.IsStatic && method.ContainingType.SpecialType == SpecialType.System_Array
                          && (method.Name is "Clear" or "Fill" or "Resize"
                              || method.Name is "Copy" or "ConstrainedCopy" && parameter?.Name is "destinationArray");
            }

            return method.Name is "Clear" or "Remove" or "RemoveAt" or "RemoveAll" or "RemoveRange" or "RemoveWhere"
                or "ExceptWith" or "IntersectWith" or "SymmetricExceptWith" or "TryTake" or "Take" or "Fill" or "Resize";
        }

        // Whether `location` is written, also as an element of a deconstruction,
        // `(items[0], n) = (null, 0)`, incremented, or passed or taken by a writable ref. An
        // `in` or `ref readonly` argument, and a `ref readonly` local, can only read it.
        private static bool IsWrittenThrough(IOperation location)
            => IsAssignmentTarget(location)
               || location.Parent is IIncrementOrDecrementOperation
               || location.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }
               || location.Syntax.Parent is RefExpressionSyntax refExpression && !IsReadOnlyRef(refExpression);

        private static bool IsAssignmentTarget(IOperation location)
        {
            var target = location;
            while (target.Parent is ITupleOperation)
                target = target.Parent;
            return target.Parent is IAssignmentOperation assignment && ReferenceEquals(assignment.Target, target);
        }

        // Whether `ref x` initializes a `ref readonly` local, which cannot write through it.
        private static bool IsReadOnlyRef(RefExpressionSyntax refExpression)
            => refExpression.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: RefTypeSyntax refType } } }
               && !refType.ReadOnlyKeyword.IsKind(SyntaxKind.None);

        // As TargetOf for the result of a call or conversion, the steps IsReturnedOrStored takes.
        private LocalTarget? ResultTargetOf(IOperation call, bool wrapped)
        {
            var (child, consumer) = ResultConsumerOf(call);
            if (!EachResultCanHold(call, child) || IsArmOnTheWay(call, child))
                return null;

            return consumer switch
            {
                IArgumentOperation { Parent: IInvocationOperation outer } when !IsInterlockedExchange(outer, interlocked) =>
                    ResultTargetOf(outer, wrapped),
                IConversionOperation { OperatorMethod: not null } conversion => ResultTargetOf(conversion, wrapped),
                _ => LocalTargetOf(child, consumer, wrapped) is { } target ? target with { ThroughCall = true } : null,
            };
        }

        // Whether ResultConsumerOf went from `value` up to `outermost` through an arm of a
        // conditional, `??` or switch expression. With `heldValue`, the left side of a `??` is none.
        private static bool IsArmOnTheWay(IOperation value, IOperation outermost, bool heldValue = false)
        {
            for (var node = value; !ReferenceEquals(node, outermost); node = node.Parent!)
            {
                if (node.Parent is IConditionalOperation or ISwitchExpressionArmOperation
                    || node.Parent is ICoalesceOperation coalesce && !(heldValue && ReferenceEquals(coalesce.Value, node)))
                {
                    return true;
                }
            }

            return false;
        }

        // A non-using local that `consumer` initializes or assigns `child` to. A using local
        // disposes what it holds, which IsOwned counts without the graph.
        private static LocalTarget? LocalTargetOf(IOperation child, IOperation? consumer, bool wrapped) => consumer switch
        {
            IVariableInitializerOperation initializer when !DeclaredLocal(initializer).IsUsing =>
                new LocalTarget(DeclaredLocal(initializer), initializer.Parent!.Syntax, wrapped),
            IAssignmentOperation { Target: ILocalReferenceOperation { Local.IsUsing: false } target } assignment
                when IsStoreOf(assignment, child) =>
                new LocalTarget(target.Local, assignment.Syntax, wrapped),
            _ => null,
        };

        // Whether what `value` yields leaves the method's hands: it is itself returned, stored
        // outside the method or disposed, or handed on to a creation, a local, an array, a
        // collection or a tuple of which that holds, or to a call or user-defined conversion
        // whose result can hold it and is returned or stored, a fluent call on it included.
        // Being somewhere inside a returned or stored expression, as a receiver, is not enough,
        // and neither is a return from a lambda or a local function, which may never run. A
        // local's own disposal counts only on every path, see IsOwned(ILocalSymbol), and so does
        // a using local it initializes, `using (var y = x)`, which disposes it. A value handed to
        // another local counts only when that local's value leaves on every normal path, so
        // `var t = s; if (k) _f = t;` does not release `s`.
        private bool IsOwned(IOperation value)
        {
            var (child, consumer) = ResultConsumerOf(value);
            return consumer switch
            {
                IReturnOperation returned => IsReturnFromHome(returned),
                IArgumentOperation { Parent: IObjectCreationOperation outer } => IsOwned(outer),
                IArgumentOperation { Parent: IInvocationOperation call } argument when IsInterlockedExchange(call, interlocked) =>
                    IsStoredByExchange(child, argument),
                IArgumentOperation { Parent: IInvocationOperation call } =>
                    CollectionInitialized(call) is { } collection ? IsOwned(collection) : IsReturnedOrStored(call),
                IArrayInitializerOperation initializer => IsOwned(ArrayCreated(initializer)),
                ICollectionExpressionOperation or ITupleOperation => IsOwned(consumer),
                IVariableInitializerOperation initializer when value is ILocalReferenceOperation && DeclaredLocal(initializer).IsUsing =>
                    false,
                IVariableInitializerOperation initializer =>
                    IsOwned(DeclaredLocal(initializer), initializer.Parent!.Syntax, everyPath: true),
                IAssignmentOperation assignment when IsStoreOf(assignment, child) =>
                    assignment.Target is ILocalReferenceOperation target
                        ? IsOwned(target.Local, assignment.Syntax, everyPath: true)
                        : IsStoredOutside(assignment.Target, assignment.Syntax),
                IConversionOperation { OperatorMethod: not null } conversion => IsReturnedOrStored(conversion),
                IInvocationOperation call when ReferenceEquals(call.Instance, child) && ReturnsReceiverType(call) =>
                    IsReturnedOrStored(call),
                _ => value is not ILocalReferenceOperation && DisposalOf(child, consumer) is not null,
            };
        }

        // A fluent call, one that returns its receiver: taken to be one when it returns the
        // receiver's own type, as a builder's `WithX` does. A method that returns a new instance
        // of its receiver's type looks the same, and is taken to hand the receiver on.
        private static bool ReturnsReceiverType(IInvocationOperation call)
            => call.Instance?.Type is { } receiverType
               && SymbolEqualityComparer.Default.Equals(call.TargetMethod.ReturnType, receiverType);

        // `return () => s.Dispose();`, `_act = s.Dispose;` or `return () => s;`: a delegate that
        // disposes or returns the local, made by the function the local is declared in from a
        // lambda or a Dispose method group, takes the value along when the delegate itself is
        // returned, stored or handed on, see IsOwned(IOperation). The delegate reads the local
        // when it runs, not when it is made, so nothing may write to the local after `start`.
        // A delegate passed straight to an API that runs it also releases the value at that call,
        // see RunsNow: `xs.ForEach(_ => s.Dispose());`, `Array.ForEach(xs, _ => s.Dispose());` and
        // `Parallel.Invoke(s.Dispose);` run it before they return, so a later write does not
        // matter. `Task.Run(() => s.Dispose());` runs it later, so the no-write rule still holds.
        // Only a disposing delegate releases by running: `Task.Run(() => s)` puts the value in a
        // task, which takes it along only when the task is returned, stored or handed on.
        // With `madeBefore`, the delegate is made before `start` gives the local its value: one
        // that has already run, as under `await Task.Run(...)`, and a method group, which is bound
        // to the older value, do not count, and the path search follows the writes after `start`.
        private bool IsReleasedByDelegate(IOperation reference, ILocalSymbol local, SyntaxNode start, bool madeBefore = false)
        {
            var (child, consumer) = ConsumerOf(reference);
            IOperation? function = null;
            var disposes = true;
            if (consumer is IMethodReferenceOperation group
                && ReferenceEquals(group.Instance, child)
                && group.Method.Name is "Dispose" or "DisposeAsync"
                && !madeBefore
                && IsInHome(reference, local))
            {
                function = group;
            }
            else if (!IsInHome(reference, local)
                     && reference.Parent is not null
                     && EnclosingLambda(reference) is { } lambda
                     && SymbolEqualityComparer.Default.Equals(FunctionOf(lambda), HomeOf(local))
                     && (DisposalOf(child, consumer) is not null
                         || ResultConsumerOf(reference).Consumer is IReturnOperation returned
                            && SymbolEqualityComparer.Default.Equals(FunctionOf(returned), lambda.Symbol)))
            {
                function = lambda;
                disposes = DisposalOf(child, consumer) is not null;
            }

            if (function?.Parent is not IDelegateCreationOperation creation)
                return false;

            var runs = disposes && DisposesOnEveryPathOf(function, reference) ? RunsNow(creation) : RunNow.No;

            // An async callback returns at its first await that does not complete, so the call
            // can return before the disposal runs: `Array.ForEach(xs, async _ => { await gate;
            // s?.Dispose(); }); s = null;` disposes nothing. It runs later, as under Task.Run.
            if (runs == RunNow.BeforeReturn && function is IAnonymousFunctionOperation { Symbol.IsAsync: true })
                runs = RunNow.Later;
            if (runs == RunNow.BeforeReturn)
                return !madeBefore;
            if (madeBefore && runs == RunNow.Later && IsWaitedFor(creation))
                return false;

            return (runs == RunNow.Later || IsOwned(creation))
                && (madeBefore || !ReferencesOf(local).Any(r => r.Write is not null && r.Position > start.Span.End));
        }

        // Whether the call that `creation` is an argument of returns a task that is awaited or
        // waited for in the same expression, so that the delegate has run when the statement ends:
        // `await Task.Run(...).ConfigureAwait(false);` or `Task.Run(...).Wait();`.
        private static bool IsWaitedFor(IDelegateCreationOperation creation)
        {
            if (creation.Parent is not IArgumentOperation { Parent: IInvocationOperation started })
                return false;

            IOperation task = started;
            while (true)
            {
                switch (task.Parent)
                {
                    case IAwaitOperation:
                        return true;
                    case IConversionOperation conversion:
                        task = conversion;
                        break;
                    case IInvocationOperation call when ReferenceEquals(call.Instance, task):
                        if (call.TargetMethod.Name is "GetResult" || call.TargetMethod is { Name: "Wait", Parameters.IsEmpty: true })
                            return true;
                        task = call;
                        break;
                    default:
                        return false;
                }
            }
        }

        private enum RunNow { No, BeforeReturn, Later }

        // Whether running `function` disposes the value `reference` reads on every normal path:
        // a Dispose method group always does. A lambda with an expression body does when no
        // conditional, `?:`, `??`, `&&` or `||`, lies between the body and the disposal; a
        // `?.` on the local itself skips only a null local, which holds nothing. A lambda with a
        // block does when the disposal is a statement of that block, see DisposalStatementOf,
        // that no earlier statement can leave before. In
        // `Array.ForEach(xs, _ => { if (dispose) s.Dispose(); })` the callback runs but skips
        // the disposal when `dispose` is false, so the call does not release `s`.
        private static bool DisposesOnEveryPathOf(IOperation function, IOperation reference)
        {
            if (function is not IAnonymousFunctionOperation { Syntax: AnonymousFunctionExpressionSyntax syntax } lambda)
                return true;

            if (syntax.Block is not { } block)
            {
                for (var node = reference.Parent; node is not null && !ReferenceEquals(node, lambda.Body); node = node.Parent)
                {
                    if (node is IConditionalOperation or ICoalesceOperation
                        || node is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr }
                        || node is IConditionalAccessOperation access && !ReferenceEquals(access.Operation, reference))
                    {
                        return false;
                    }
                }

                return true;
            }

            return DisposalStatementOf(reference) is { } statement
                   && ReferenceEquals(statement.Parent, block)
                   && !AnyCanLeave(block.Statements, 0, block.Statements.IndexOf(statement));
        }

        // Whether the API a delegate is passed straight to runs it: `List<T>.ForEach`,
        // `Array.ForEach` and the synchronous `System.Threading.Tasks.Parallel` methods, `Invoke`,
        // `For` and `ForEach`, run it before they return. `Task.Run` and the asynchronous
        // `Parallel.ForAsync` and `Parallel.ForEachAsync` run it later: an unawaited
        // `Parallel.ForEachAsync` can return before its callback reads the local. A params argument, as in `Parallel.Invoke(a, b)`, is
        // reached through its implicit array. Matched on the containing type's metadata name, so
        // a user's own `ForEach` or `Run` runs nothing.
        private static RunNow RunsNow(IDelegateCreationOperation creation)
        {
            IOperation node = creation;
            while (node.Parent is IArrayInitializerOperation or IArrayCreationOperation { IsImplicit: true })
                node = node.Parent;

            if (node.Parent is not IArgumentOperation { Parent: IInvocationOperation call })
                return RunNow.No;

            var type = call.TargetMethod.ContainingType.OriginalDefinition;
            var name = type.ContainingNamespace?.ToDisplayString() + "." + type.MetadataName;
            return name switch
            {
                "System.Collections.Generic.List`1" when string.Equals(call.TargetMethod.Name, "ForEach", StringComparison.Ordinal) => RunNow.BeforeReturn,
                "System.Array" when string.Equals(call.TargetMethod.Name, "ForEach", StringComparison.Ordinal) => RunNow.BeforeReturn,
                "System.Threading.Tasks.Parallel" => call.TargetMethod.Name switch
                {
                    "Invoke" or "For" or "ForEach" => RunNow.BeforeReturn,
                    "ForAsync" or "ForEachAsync" => RunNow.Later,
                    _ => RunNow.No,
                },
                "System.Threading.Tasks.Task" when string.Equals(call.TargetMethod.Name, "Run", StringComparison.Ordinal) => RunNow.Later,
                _ => RunNow.No,
            };
        }

        private static IAnonymousFunctionOperation? EnclosingLambda(IOperation operation)
        {
            for (var node = operation.Parent; node is not null; node = node.Parent)
            {
                if (node is IAnonymousFunctionOperation lambda)
                    return lambda;
            }

            return null;
        }

        // `return Wrap(x);`, `return await Wrap(x);`, `return (View)x;` or `_field = Wrap(x);`: a
        // value passed to a method or a user-defined conversion whose result is returned or
        // stored, which the method may have handed on. A result that cannot hold the value, void,
        // a string, a value type such as bool or an array of one, hands nothing on, and through an
        // await that is the result of the task: `await ValidateAsync(h)` of a Task<bool> yields a
        // bool. A result kept in a local, `var next = Wrap(x); _f = next;`, is followed as a
        // constructor result is, see IsOwned(IOperation): the local's value must leave on every
        // normal path.
        private bool IsReturnedOrStored(IOperation call)
        {
            var (child, consumer) = ResultConsumerOf(call);
            if (!EachResultCanHold(call, child))
                return false;

            return consumer switch
            {
                IReturnOperation returned => IsReturnFromHome(returned),
                IArgumentOperation { Parent: IInvocationOperation outer } argument when IsInterlockedExchange(outer, interlocked) =>
                    IsStoredByExchange(child, argument),
                IArgumentOperation { Parent: IInvocationOperation outer } => IsReturnedOrStored(outer),
                IConversionOperation { OperatorMethod: not null } conversion => IsReturnedOrStored(conversion),
                IVariableInitializerOperation initializer when !DeclaredLocal(initializer).IsUsing =>
                    IsOwned(DeclaredLocal(initializer), initializer.Parent!.Syntax, everyPath: true),
                IAssignmentOperation assignment when IsStoreOf(assignment, child) =>
                    assignment.Target is ILocalReferenceOperation target
                        ? IsOwned(target.Local, assignment.Syntax, everyPath: true)
                        : IsStoredOutside(assignment.Target, assignment.Syntax),
                _ => false,
            };
        }

        private static bool EachResultCanHold(IOperation call, IOperation outermost)
        {
            for (var node = call; ; node = node.Parent!)
            {
                if (node is IInvocationOperation or IAwaitOperation or IConversionOperation { OperatorMethod: not null }
                    && !CanHold(node.Type))
                    return false;

                if (ReferenceEquals(node, outermost))
                    return true;
            }
        }

        // An array can hold what its elements can, at any depth, and a nullable value type what
        // its underlying type can: `string[]`, `int[][]`, `int?` and `int?[]` cannot.
        private static bool CanHold(ITypeSymbol? type) => type switch
        {
            IArrayTypeSymbol array => CanHold(array.ElementType),
            INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable => CanHold(nullable.TypeArguments[0]),
            null or { SpecialType: SpecialType.System_Void or SpecialType.System_String } => false,
            INamedTypeSymbol { IsValueType: true, IsGenericType: false } => false,
            _ => true,
        };

        private bool IsReturnFromHome(IReturnOperation returned)
            => FunctionOf(returned) is var function
               && (SymbolEqualityComparer.Default.Equals(function, _home) || SymbolEqualityComparer.Default.Equals(function, _origin));

        // Whether `argument`, holding `value`, is the `value` argument of an Interlocked.Exchange
        // or CompareExchange that stores it outside the method, as an assignment to the location
        // would, see IsStoredOutside: a local location, or an element of an array the method
        // drops, does not. The comparand is only compared. CompareExchange stores the value only
        // when the comparison succeeds, so it counts only for a local the method disposes when
        // the comparison fails, see IsDisposedOnFailure.
        private bool IsStoredByExchange(IOperation value, IArgumentOperation argument)
        {
            if (argument is not { Parameter.Ordinal: 1, Parent: IInvocationOperation invocation }
                || !IsInterlockedExchange(invocation, interlocked))
            {
                return false;
            }

            if (invocation.TargetMethod.Name is "CompareExchange"
                && (WithoutConversions(value) is not ILocalReferenceOperation local
                    || !IsDisposedOnFailure(invocation, local.Local)))
            {
                return false;
            }

            // Arguments are listed in evaluation order, so a named `location1:` need not come first.
            var location = invocation.Arguments.First(a => a.Parameter?.Ordinal == 0).Value;
            return IsStoredOutside(location, invocation.Syntax);
        }

        // `if (Interlocked.CompareExchange(ref _x, s, null) != null) s.Dispose();`: the call is
        // the condition of an if statement, compared by a built-in `!=` with the comparand, or by
        // `is not null` when the comparand is null, so the branch runs exactly when the
        // comparison failed and nothing was stored. A user-defined `!=` decides for itself. The
        // branch must dispose the local as its statement, or as a statement of its block with
        // nothing before it that can leave or writes to the local. Other shapes, such as the
        // result kept in a local, are not recognized, and the value is still reported.
        private bool IsDisposedOnFailure(IInvocationOperation exchange, ILocalSymbol local)
        {
            var comparand = exchange.Arguments.First(a => a.Parameter?.Ordinal == 2).Value;
            var (child, consumer) = ConsumerOf(exchange);
            if (!IsNullPreserving(exchange, child))
                return false;
            var fails = consumer switch
            {
                IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison =>
                    IsSameValue(ReferenceEquals(comparison.LeftOperand, child) ? comparison.RightOperand : comparison.LeftOperand, comparand, comparison),
                IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } =>
                    YieldsNoValue(constant.Value) && YieldsNoValue(comparand),
                _ => false,
            };
            if (!fails || consumer!.Syntax.Parent is not IfStatementSyntax ifStatement
                || !ReferenceEquals(ifStatement.Condition, consumer.Syntax))
            {
                return false;
            }

            var references = ReferencesOf(local);
            foreach (var (reference, write, position) in references)
            {
                if (position <= ifStatement.Condition.Span.End || !ifStatement.Statement.Span.Contains(reference.Syntax.Span))
                    continue;
                if (write is not null)
                    return false;
                if (DisposalStatementOf(reference) is { } disposal
                    && (ReferenceEquals(disposal, ifStatement.Statement)
                        || ifStatement.Statement is BlockSyntax block
                        && ReferenceEquals(disposal.Parent, block)
                        && !AnyCanLeave(block.Statements, 0, block.Statements.IndexOf(disposal))))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether two operands of `comparison` yield the same value: both null or default, or both
        // read the same plain local or by-value parameter that nothing in the comparison writes,
        // as a ref argument between the two reads would, and that no lambda or local function
        // writes or ref alias reaches, since a call in the comparison may run it. A field may
        // change between the two reads, the exchange itself writes one, and a ref local or
        // parameter may alias the location.
        private bool IsSameValue(IOperation left, IOperation right, IOperation comparison)
        {
            left = WithoutConversions(left)!;
            right = WithoutConversions(right)!;
            if (YieldsNoValue(left) && YieldsNoValue(right))
                return true;

            ISymbol? read = (left, right) switch
            {
                (ILocalReferenceOperation { Local.RefKind: RefKind.None } a, ILocalReferenceOperation b)
                    when SymbolEqualityComparer.Default.Equals(a.Local, b.Local) => a.Local,
                (IParameterReferenceOperation { Parameter.RefKind: RefKind.None } a, IParameterReferenceOperation b)
                    when SymbolEqualityComparer.Default.Equals(a.Parameter, b.Parameter) => a.Parameter,
                _ => null,
            };
            return read switch
            {
                ILocalSymbol local => !IsWrittenOutOfOrder(local, ReferencesOf(local)) && !IsWrittenIn(comparison, read),
                IParameterSymbol parameter => !IsWrittenOutOfOrder(parameter, comparison) && !IsWrittenIn(comparison, read),
                _ => false,
            };
        }

        private static bool IsWrittenIn(IOperation operation, ISymbol symbol)
            => operation.DescendantsAndSelf().Any(node => node switch
            {
                ILocalReferenceOperation local => SymbolEqualityComparer.Default.Equals(local.Local, symbol) && WriteOf(local) is not null,
                IParameterReferenceOperation parameter =>
                    SymbolEqualityComparer.Default.Equals(parameter.Parameter, symbol) && WriteOf(parameter) is not null,
                _ => false,
            });

        // A write to a by-value parameter the source order cannot place, as for a local, see
        // IsWrittenOutOfOrder(ILocalSymbol, ...): one in a lambda or local function other than
        // the parameter's own, or one through a ref alias. The whole body around `within` is
        // searched.
        private static bool IsWrittenOutOfOrder(IParameterSymbol parameter, IOperation within)
        {
            var root = within;
            while (root.Parent is not null)
                root = root.Parent;
            var home = parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } function
                ? function
                : null;
            return root.Descendants().OfType<IParameterReferenceOperation>().Any(reference =>
                SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter)
                && (reference.Syntax.Parent is RefExpressionSyntax refExpression && !IsReadOnlyRef(refExpression)
                    || WriteOf(reference) is not null && !SymbolEqualityComparer.Default.Equals(FunctionOf(reference), home)));
        }

        // Whether the value a local holds from `start` on leaves the method: the local is a using
        // local, or, before anything is written to it again, it is disposed on every path, or its
        // value is returned, stored or handed on. A write that wraps the value in itself keeps it.
        // With `everyPath`, a hand-off counts only when every normal path from `start` passes a
        // release, see LeavesFrom.
        private bool IsOwned(ILocalSymbol local, SyntaxNode start, bool everyPath)
        {
            if (!_owned.TryGetValue(local, out var byStart))
                _owned[local] = byStart = new Dictionary<(SyntaxNode Start, bool EveryPath), bool>();
            if (byStart.TryGetValue((start, everyPath), out var owned))
                return owned;

            byStart[(start, everyPath)] = false;
            return byStart[(start, everyPath)] = LeavesFrom(local, start, everyPath);
        }

        // Without `everyPath`, the first release in source order counts, see
        // LeavesInSourceOrder. With it, the rule of Classify applies, see PathOutcomeFrom: a
        // disposal on every path that the source order proves releases the value, and otherwise,
        // when a reference hands the value on, the graph search decides, and the value leaves
        // only when no path loses it. Only a Leaked outcome counts as not owned. A path that
        // passes only a wrapper hand-off counts as leaving, as it does today: in
        // IsOwned(IOperation) a constructor
        // argument is owned when its creation is, so in `var b = new BufferedStream(s); return
        // new StreamReader(b);` the source order already counts `b` as leaving, and both `s`
        // and `b` are transferred. When the graph cannot place `start` or a release, the source
        // order decides.
        private bool LeavesFrom(ILocalSymbol local, SyntaxNode start, bool everyPath)
        {
            if (local.IsUsing)
                return true;
            if (everyPath && PathOutcomeFrom(local, start) is { } outcome)
                return outcome != PathOutcome.Leaked;
            return LeavesInSourceOrder(local, start);
        }

        private bool LeavesInSourceOrder(ILocalSymbol local, SyntaxNode start)
        {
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

                if (IsInLoopWritingLocal(reference.Syntax, start, references)
                    || IsInDroppingWriteOfItself(reference, local))
                {
                    continue;
                }

                if (IsDisposedOnEveryPath(reference, start) || IsOwned(reference)
                    || IsReleasedByDelegate(reference, local, start))
                {
                    return true;
                }
            }

            return false;
        }

        // A field, property, indexer or array element, or a ref or out parameter, holds the value
        // past the method, unless what holds the member or element does not outlive the method
        // itself. A field of a struct copied into a by-value parameter is part of the copy. A field
        // of a struct local holds the value in the local, see IsStructLocalHeldOutside. A member
        // set in an object initializer holds the value in the object created. A value a later
        // store replaces in the member of a local's object is no longer held there, see
        // IsReplacedBeforeDisposal.
        private bool IsStoredOutside(IOperation target, SyntaxNode start) => target switch
        {
            IMemberReferenceOperation or IArrayElementReferenceOperation when IsImplicitReceiver(HolderOf(target)) =>
                ObjectInitializedBy(target.Parent) is { } created && IsOwned(created),
            IFieldReferenceOperation { Instance: var instance } when IsCopyOfStruct(instance) =>
                WithoutConversions(instance) is ILocalReferenceOperation { Local: var copy }
                && !IsReplacedBeforeDisposal(target, start) && IsStructLocalHeldOutside(copy, start),
            IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation =>
                !IsReplacedBeforeDisposal(target, start) && IsHeldOutside(HolderOf(target), start),
            IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false,
        };

        // Whether what `store` puts in a field or property of the object a plain local holds is
        // replaced before that object is disposed: by a later store to the same member through
        // the local that runs on every path from the store, with no write to the local and no
        // disposal of it on every path between, or by the next pass of a loop around the store
        // that gives the local no new object and cannot leave. An element or an indexer is not
        // followed, since it stores at an index or key, and a loop usually uses another each pass.
        private bool IsReplacedBeforeDisposal(IOperation target, SyntaxNode store)
        {
            if (target is not IMemberReferenceOperation { Instance: var instance } member
                || target is IPropertyReferenceOperation { Property.IsIndexer: true }
                || WithoutConversions(instance) is not ILocalReferenceOperation { Local: { RefKind: RefKind.None } holder }
                || holder.DeclaringSyntaxReferences is not [var declaration])
            {
                return false;
            }

            var references = ReferencesOf(holder);
            var disposals = references
                .Where(r => r.Write is null && r.Position > store.Span.End)
                .Select(r => DisposalStatementOf(r.Reference))
                .OfType<StatementSyntax>()
                .Where(disposal => RunsAfterEveryPathFrom(store, disposal))
                .ToList();
            if (IsInLoopKeepingTheObject(store, declaration.GetSyntax(), references, disposals))
                return true;

            foreach (var (reference, write, position) in references)
            {
                if (position <= store.Span.End)
                    continue;
                if (write is not null)
                    return false;
                if (DisposalStatementOf(reference) is { } disposal && RunsAfterEveryPathFrom(store, disposal))
                    return false;
                if (StoreToMember(reference, member.Member)?.Syntax.Parent is ExpressionStatementSyntax replacement
                    && RunsAfterEveryPathFrom(store, replacement))
                {
                    return true;
                }
            }

            return false;
        }

        // `h.Member = value`, through the local `reference` reads, or null.
        private static ISimpleAssignmentOperation? StoreToMember(IOperation reference, ISymbol member)
        {
            var (child, consumer) = ConsumerOf(reference);
            return consumer is IMemberReferenceOperation { Parent: ISimpleAssignmentOperation assignment } access
                && ReferenceEquals(assignment.Target, access)
                && ReferenceEquals(access.Instance, child)
                && SymbolEqualityComparer.Default.Equals(access.Member, member)
                    ? assignment
                    : null;
        }

        // Whether a loop around `store`, inside the declaration of the local, writes nothing to
        // the local, cannot be ended by a pass, see CanExit, and holds none of `disposals`, the
        // disposals of the local on every path from the store: its next pass stores into the same
        // object again, over a value nothing disposed. Within a lambda or local function, the loops
        // around it are not followed.
        private static bool IsInLoopKeepingTheObject(
            SyntaxNode store, SyntaxNode declaration, List<LocalReference> references, List<StatementSyntax> disposals)
        {
            for (var ancestor = store.Parent;
                 ancestor is not null && !ancestor.Span.Contains(declaration.Span);
                 ancestor = ancestor.Parent)
            {
                if (ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    return false;
                if (LoopBody(ancestor) is not null && !CanExit(ancestor) && !AnyWriteWithin(ancestor, references)
                    && !disposals.Exists(disposal => ancestor.Span.Contains(disposal.Span)))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether a struct local holds what `store` put in one of its fields past the method. The
        // local is its own storage, so no other local shares it, and a copy made before the
        // store does not hold the value: only the local's value from the store on counts, when
        // it is returned, stored or handed on, or disposed on every path after a statement that
        // holds the store, before anything is written to it again.
        private bool IsStructLocalHeldOutside(ILocalSymbol local, SyntaxNode store)
            => !IsWrittenOutOfOrder(local, ReferencesOf(local)) && (IsOwned(local, store, everyPath: false) || IsDisposedAfter(local, store));

        private static bool IsCopyOfStruct(IOperation? instance) => WithoutConversions(instance) switch
        {
            ILocalReferenceOperation { Local: { RefKind: RefKind.None, Type.IsValueType: true } } => true,
            IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.IsValueType: true } } => true,
            _ => false,
        };

        // Whether the object a member or element belongs to outlives the method. A static member,
        // a parameter, `this`, a call result and any other value the method did not create may be
        // shared. A creation outlives it when it is itself returned, stored or disposed, a local
        // or an assignment to one, `(o = new Outer())`, when the object the local holds at `start`
        // does, see IsHeldOutside(ILocalSymbol), and `a ?? b` or `flag ? a : b` when each operand
        // does.
        private bool IsHeldOutside(IOperation? holder, SyntaxNode start) => WithoutConversions(holder) switch
        {
            ILocalReferenceOperation local => IsHeldOutside(local.Local, start),
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } => IsHeldOutside(target.Local, start),
            IConditionalAccessInstanceOperation instance => IsHeldOutside(AccessedBy(instance), start),
            (IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation) and var member =>
                IsHeldOutside(HolderOf(member), start),
            IConditionalOperation conditional =>
                IsHeldOutside(conditional.WhenTrue, start) && IsHeldOutside(conditional.WhenFalse, start),
            ICoalesceOperation coalesce => IsHeldOutside(coalesce.Value, start) && IsHeldOutside(coalesce.WhenNull, start),
            var created when IsNewObject(created) => IsOwned(created!),
            _ => true,
        };

        // A local can be followed to the object it holds only when it is a plain local the method
        // gives nothing but new objects, see IsNewObject, and null or default, which give it no
        // object at all. Then the object at `store` is taken to be the one created by the last write
        // of a new object before it. It outlives the method when it is stored or yielded on every
        // path from that write to the store, see IsHandedOnBefore, when it is returned or stored
        // after the store, or when it is disposed on every path after a statement that holds the
        // store, see IsDisposedAfter. A write inside the store, as in `(o = new Outer()).Inner = x`,
        // gives the local the object the store sees, and nothing before the store has seen it. A
        // local given no object before the store holds nothing the store could outlive the method
        // in, and a write after the store does not change the object the store went into. A ref
        // local, a foreach, using, pattern or out variable, and a local given an existing object
        // before the store or written where the source order cannot place it may hold an object
        // from anywhere.
        private bool IsHeldOutside(ILocalSymbol local, SyntaxNode store)
        {
            if (local.RefKind != RefKind.None
                || local.IsUsing
                || local.DeclaringSyntaxReferences is not [var declaration]
                || declaration.GetSyntax() is not VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } declarator)
            {
                return true;
            }

            var references = ReferencesOf(local);
            if (IsWrittenOutOfOrder(local, references))
                return true;

            SyntaxNode? creation = null;
            ILocalSymbol? aliased = null;
            if (declarator.Initializer is not null)
            {
                var initial = ((IVariableDeclaratorOperation)semanticModel.GetOperation(declarator)!).Initializer!.Value;
                if (!YieldsNoValue(initial))
                {
                    if (!IsNewObject(initial) && (aliased = AliasedBy(initial, declarator, store)) is null)
                        return true;
                    creation = declarator;
                }
            }

            foreach (var (_, write, position) in references)
            {
                if (write is ISimpleAssignmentOperation { Value: var cleared } && YieldsNoValue(cleared))
                    continue;
                if (write is null || position > store.Span.End)
                    continue;
                if (write is not ISimpleAssignmentOperation assignment || !IsNewObject(assignment.Value))
                    return true;
                if (position <= store.SpanStart || store.Span.Contains(write.Syntax.Span))
                    (creation, aliased) = (write.Syntax, null);
            }

            return creation is not null
                && (IsHandedOnBefore(local, creation, store) || IsOwned(local, store, everyPath: false) || IsDisposedAfter(local, store)
                    || aliased is not null && IsHeldOutside(aliased, store));
        }

        // `var b = a;`: the plain local whose object a local is initialized with, when nothing
        // writes to it from there to the store, so both hold the same object at the store, and
        // it outlives the method when it does through either. Only an identity or reference
        // conversion keeps the object. Null for anything else, a parameter included. A local
        // declared earlier cannot alias a later one, so following aliases ends.
        private ILocalSymbol? AliasedBy(IOperation initial, SyntaxNode declarator, SyntaxNode store)
        {
            while (initial is IConversionOperation { OperatorMethod: null, Conversion: { IsIdentity: true } or { IsReference: true } } conversion)
                initial = conversion.Operand;
            if (initial is not ILocalReferenceOperation { Local: { RefKind: RefKind.None } aliased })
                return null;
            return ReferencesOf(aliased).Exists(r => r.Write is not null && r.Position > declarator.SpanStart && r.Position <= store.Span.End)
                ? null
                : aliased;
        }

        // Whether the object a local holds at `store` is disposed on every path after a statement
        // that holds the store, before anything is written to the local: a later statement of the
        // block of that statement, or of the finally of a try statement around it. A statement
        // that holds the store and can leave by a jump, a return, a throw or a yield, and one in
        // a lambda or local function, does not count. `if (flag) { h.Item = x; } h.Dispose();` and
        // `try { h.Item = x; } finally { h.Dispose(); }` dispose what the store put in `h`.
        private bool IsDisposedAfter(ILocalSymbol local, SyntaxNode store)
        {
            var references = ReferencesOf(local);
            if (IsInUsingOf(local, references, store))
                return true;

            foreach (var (reference, write, position) in references)
            {
                if (position <= store.Span.End || IsInLoopWritingLocal(reference.Syntax, store, references))
                    continue;
                if (write is not null)
                    return false;
                if (DisposalStatementOf(reference) is { } disposal && RunsAfterEveryPathFrom(store, disposal))
                    return true;
            }

            return false;
        }

        // Whether `store` is in the body of a `using (x)`, `using (var y = x)` or their await
        // forms, of the local, not in a lambda or local function there, and nothing in that body
        // writes to the local. The using disposes, at the end of its body, the object the local
        // holds at the store. Only for a reference type: a using of a struct local disposes a
        // copy taken before the store.
        private static bool IsInUsingOf(ILocalSymbol local, List<LocalReference> references, SyntaxNode store)
        {
            if (!local.Type.IsReferenceType)
                return false;

            foreach (var (reference, _, _) in references)
            {
                if (UsingOf(ConsumerOf(reference)) is not IUsingOperation { Body.Syntax: var body } || !body.Span.Contains(store.Span))
                    continue;

                return !store.Ancestors().TakeWhile(a => !ReferenceEquals(a, body))
                           .Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                       && !references.Any(r => r.Write is not null && body.Span.Contains(r.Reference.Syntax.Span));
            }

            return false;
        }

        // Whether `disposal` runs on every path once some statement that holds `store` has run.
        private static bool RunsAfterEveryPathFrom(SyntaxNode store, StatementSyntax disposal)
        {
            for (var holder = store.FirstAncestorOrSelf<StatementSyntax>(); holder is not null; holder = EnclosingStatement(holder))
            {
                if (holder.Parent is BlockSyntax { Parent: TryStatementSyntax { Finally.Block: var finallyBlock } tryStatement } tryBlock
                    && ReferenceEquals(tryStatement.Block, tryBlock)
                    && ReferenceEquals(disposal.Parent, finallyBlock)
                    && !AnyCanLeave(finallyBlock.Statements, 0, finallyBlock.Statements.IndexOf(disposal)))
                {
                    return true;
                }

                // A break or continue of the loop whose body `holder` is stays in that loop, the
                // next statement out.
                if (ReferenceEquals(LoopBody(holder.Parent!), holder) ? CanLeave(holder.Parent!) : CanLeave(holder))
                    return false;
                if (RunsOnEveryPathAfterStatement(holder, disposal))
                    return true;
            }

            return false;
        }

        // The statement around `statement`, or null at the edge of the method, a lambda or a
        // local function.
        private static StatementSyntax? EnclosingStatement(StatementSyntax statement)
        {
            foreach (var ancestor in statement.Ancestors())
            {
                if (ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    return null;
                if (ancestor is StatementSyntax enclosing)
                    return enclosing;
            }

            return null;
        }

        // Whether the object a local is given at `creation` is stored, or yielded, before `store`,
        // on every path that reaches the store: IsOwned(ILocalSymbol) sees only what comes after
        // it. The creation's statement must be a statement of a block whose later statement holds
        // the store, with no loop between that may give the local a newer object on its next
        // pass. The hand-off must be a statement of that block between the two, run by the method
        // itself, not by a lambda, and must store or yield the local itself. A disposal before the
        // store does not dispose what the store puts in the object, and a return before it leaves
        // on a path that never reaches it, so neither counts, and neither does an alias, a wrapper
        // or a conditional, which may do either. Only a write of null or default can come between
        // the creation and the store, see IsHeldOutside(ILocalSymbol).
        private bool IsHandedOnBefore(ILocalSymbol local, SyntaxNode creation, SyntaxNode store)
        {
            var references = ReferencesOf(local);
            if (creation.FirstAncestorOrSelf<StatementSyntax>() is not { Parent: BlockSyntax or SwitchSectionSyntax } anchor
                || StatementIn(store, anchor.Parent) is not { } storeStatement
                || storeStatement.SpanStart <= anchor.SpanStart
                || IsInLoopWritingLocal(store, creation, references)
                || !SymbolEqualityComparer.Default.Equals(semanticModel.GetEnclosingSymbol(store.SpanStart), local.ContainingSymbol)
                || anchor.Parent.ChildNodes().OfType<LabeledStatementSyntax>()
                    .Any(label => label.SpanStart > anchor.SpanStart && label.SpanStart <= storeStatement.SpanStart))
            {
                return false;
            }

            foreach (var (reference, write, position) in references)
            {
                if (position > anchor.Span.End
                    && position < storeStatement.SpanStart
                    && write is null
                    && ReferenceEquals(StatementIn(reference.Syntax, anchor.Parent), reference.Syntax.FirstAncestorOrSelf<StatementSyntax>())
                    && IsInHome(reference, local)
                    && IsStoredOrYielded(reference))
                {
                    return true;
                }
            }

            return false;
        }

        // The statement of `parent`, a block or a switch section, that holds `node`.
        private static StatementSyntax? StatementIn(SyntaxNode node, SyntaxNode parent)
            => node.FirstAncestorOrSelf<StatementSyntax, SyntaxNode>(
                static (statement, parent) => ReferenceEquals(statement.Parent, parent), parent);

        // `_field = x;` or `yield return x;`, of the local itself, through no conversion but a
        // built-in one, as a statement of its own: an assignment inside a condition, a `?.` or a
        // larger expression may not run. The location must belong to `this`, a static member or
        // a parameter: one of an object in a local, or of an object being created, outlives the
        // method only when that object does, which may hold on another path than the store's.
        private bool IsStoredOrYielded(IOperation reference)
        {
            var value = reference;
            while (value.Parent is IConversionOperation { OperatorMethod: null } conversion)
                value = conversion;

            return value.Parent switch
            {
                IReturnOperation { Kind: OperationKind.YieldReturn } yielded => IsReturnFromHome(yielded),
                ISimpleAssignmentOperation { Parent: IExpressionStatementOperation } assignment
                    when ReferenceEquals(assignment.Value, value) => IsRootedOutside(assignment.Target),
                _ => false,
            };
        }

        // A field, property or element of `this`, of a static member or of a parameter, through
        // other fields, properties and elements, or a ref or out parameter. A field of a struct
        // copied into a by-value parameter is part of the copy.
        private static bool IsRootedOutside(IOperation target) => target switch
        {
            IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            IFieldReferenceOperation { Instance: var instance } when IsCopyOfStruct(instance) => false,
            IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation =>
                WithoutConversions(HolderOf(target)) switch
                {
                    null => true,
                    IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
                    IParameterReferenceOperation => true,
                    var holder => IsRootedOutside(holder),
                },
            _ => false,
        };

        // An object, array, anonymous object or collection expression the method creates. A
        // struct made by `new` may wrap existing storage, as `new Span<T>(array)` does, so it is
        // not one.
        private static bool IsNewObject(IOperation? operation) => WithoutConversions(operation) switch
        {
            IArrayCreationOperation or IAnonymousObjectCreationOperation or ICollectionExpressionOperation => true,
            (IObjectCreationOperation or IDynamicObjectCreationOperation or ITypeParameterObjectCreationOperation)
                and var creation => creation.Type is { IsValueType: false },
            _ => false,
        };

        // The value `o` of `o?.Inner`: the operand of the conditional access whose WhenNotNull
        // holds the instance.
        private static IOperation AccessedBy(IConditionalAccessInstanceOperation instance)
        {
            IOperation node = instance;
            while (node.Parent is not IConditionalAccessOperation access || !ReferenceEquals(access.WhenNotNull, node))
                node = node.Parent!;
            return ((IConditionalAccessOperation)node.Parent).Operation;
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

        // `x = value`. Compound assignments and deconstructions store a value computed from the
        // operand, not the operand. `x ??= value` stores nothing when x is already set, so a value
        // created before it may be dropped.
        private static bool IsStoreOf(IAssignmentOperation assignment, IOperation value)
            => assignment is ISimpleAssignmentOperation && ReferenceEquals(assignment.Value, value);

        // `x = new BufferedStream(x)`: the write hands the local's old value to a creation, or a
        // chain of them, whose result it stores back in the local. Through a conditional, `??` or
        // switch expression, every arm must keep the old value, by wrapping it, by being the local
        // itself, or by throwing: in `x = flag ? new GZipStream(x, ...) : File.OpenRead(path)` the
        // other arm drops it.
        private static bool IsWrapOfItself(IOperation write, ILocalSymbol local)
            => write is ISimpleAssignmentOperation assignment
               && ResultArmsOf(assignment.Value).All(arm => WithoutConversions(arm) switch
               {
                   IThrowOperation => true,
                   ILocalReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Local, local),
                   _ => WrapsLocal(arm, local, assignment),
               });

        // Whether `reference` goes back into its own local, itself or wrapped, by a write that may
        // drop the old value, see IsWrapOfItself: `s = flag ? new GZipStream(s, ...) :
        // File.OpenRead(path)` keeps `s` on one arm only, so what the local holds after the write
        // says nothing of `s`. A value the write's right-hand side stores elsewhere, as
        // `s = Interlocked.Exchange(ref _x, s)` does, still counts.
        private static bool IsInDroppingWriteOfItself(IOperation reference, ILocalSymbol local)
        {
            for (var node = reference.Parent; node is not null; node = node.Parent)
            {
                if (node is ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                    && SymbolEqualityComparer.Default.Equals(target.Local, local)
                    && assignment.Value.Syntax.Span.Contains(reference.Syntax.Span))
                {
                    return IsStoredBy(reference, assignment) && !IsWrapOfItself(assignment, local);
                }
            }

            return false;
        }

        private static bool WrapsLocal(IOperation arm, ILocalSymbol local, ISimpleAssignmentOperation assignment)
        {
            foreach (var reference in arm.DescendantsAndSelf().OfType<ILocalReferenceOperation>())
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

        // The operands that may be the result of `value`: each arm of a conditional, `??` or
        // switch expression, followed through built-in conversions, or `value` itself.
        private static IEnumerable<IOperation> ResultArmsOf(IOperation value)
        {
            var operation = value;
            while (operation is IConversionOperation { OperatorMethod: null } conversion)
                operation = conversion.Operand;
            return operation switch
            {
                IConditionalOperation { WhenFalse: { } whenFalse } conditional =>
                    ResultArmsOf(conditional.WhenTrue).Concat(ResultArmsOf(whenFalse)),
                ICoalesceOperation coalesce => ResultArmsOf(coalesce.Value).Concat(ResultArmsOf(coalesce.WhenNull)),
                ISwitchExpressionOperation switchExpression => switchExpression.Arms.SelectMany(arm => ResultArmsOf(arm.Value)),
                _ => [value],
            };
        }

        private static bool IsStoredBy(IOperation creation, IOperation assignment)
        {
            var consumer = ResultConsumerOf(creation).Consumer;
            return consumer is IArgumentOperation { Parent: IObjectCreationOperation outer }
                ? IsStoredBy(outer, assignment)
                : ReferenceEquals(consumer, assignment);
        }

        // A write the source order cannot place: one in a lambda, query clause or local function,
        // which may run at any call, or one through a writable ref alias of the local,
        // `ref var r = ref s;`. A `ref readonly` alias cannot write it.
        private static bool IsWrittenOutOfOrder(ILocalSymbol local, List<LocalReference> references)
        {
            foreach (var (reference, write, _) in references)
            {
                if (reference.Syntax.Parent is RefExpressionSyntax refExpression && !IsReadOnlyRef(refExpression)
                    || write is not null && !IsInHome(reference, local))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether a loop holding `reference` but not `start` writes to the local too: from the
        // second pass on, the reference reads the value written. The graph uses it only to
        // route, see IsReadOnLaterPass; the source order skips such a reference, see
        // ClassifyInSourceOrder.
        private static bool IsInLoopWritingLocal(SyntaxNode reference, SyntaxNode start, List<LocalReference> references)
        {
            for (var ancestor = reference.Parent;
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

        // Whether a pass of `loop` can end it: a break of the loop itself, or a return, throw,
        // goto or jump out of it. A continue starts the next pass.
        private static bool CanExit(SyntaxNode loop)
            => CanLeave(loop)
               || loop.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                   .OfType<BreakStatementSyntax>()
                   .Any(jump => ReferenceEquals(JumpTargetOf(jump), loop));

        private static StatementSyntax? LoopBody(SyntaxNode node) => node switch
        {
            WhileStatementSyntax loop => loop.Statement,
            DoStatementSyntax loop => loop.Statement,
            ForStatementSyntax loop => loop.Statement,
            CommonForEachStatementSyntax loop => loop.Statement,
            _ => null,
        };

        private static bool AnyWriteWithin(SyntaxNode node, List<LocalReference> references)
        {
            foreach (var (reference, write, _) in references)
            {
                if (write is not null && node.Span.Contains(reference.Syntax.Span))
                    return true;
            }

            return false;
        }

        private List<LocalReference> ReferencesOf(ILocalSymbol local) => index.ReferencesOf(local);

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
