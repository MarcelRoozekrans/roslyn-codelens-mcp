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
                var ownership = new OwnershipAnalysis(RootOf(value), semanticModel, interlocked).Classify(local);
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

    // Whether `value`, a reference to a local or a creation, sits in a returned expression or on
    // the right of an assignment to a field, property or out parameter. Walking up from the
    // reference the semantic model bound, instead of matching an identifier's text, is what keeps
    // a same-named local in a lambda or local function from acknowledging this one.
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
    // object creation, target-typed `new()` included, or a method call, factory methods included,
    // awaited or not. An element, field or property read, a cast or `as` of an existing value, a
    // parameter, an Interlocked.Exchange or CompareExchange, which yields the old value of its
    // location, and a conditional or `??` with an operand that creates nothing are not.
    private static bool CreatesValue([NotNullWhen(true)] IOperation? operation, INamedTypeSymbol? interlocked)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;

        return operation switch
        {
            IObjectCreationOperation => true,
            IInvocationOperation invocation => !IsInterlockedExchange(invocation, interlocked),
            IAwaitOperation { Operation: IInvocationOperation awaited } => !IsInterlockedExchange(awaited, interlocked),
            IConditionalOperation conditional =>
                CreatesValue(conditional.WhenTrue, interlocked) && CreatesValue(conditional.WhenFalse, interlocked),
            ICoalesceOperation coalesce =>
                CreatesValue(coalesce.Value, interlocked) && CreatesValue(coalesce.WhenNull, interlocked),
            _ => false,
        };
    }

    // System.Threading.Interlocked.Exchange or CompareExchange, generic or typed. Both return the
    // value the location passed by ref held before the call.
    private static bool IsInterlockedExchange(IInvocationOperation invocation, INamedTypeSymbol? interlocked)
        => invocation.TargetMethod.Name is "Exchange" or "CompareExchange"
           && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, interlocked);

    // Whether `value` is the `value` argument of an Interlocked.Exchange or CompareExchange whose
    // location is a field, an array element or a ref or out parameter. That stores it outside the
    // method, as an assignment to the location would. The comparand is only compared.
    private static bool IsStoredByExchange(IOperation value, INamedTypeSymbol? interlocked)
    {
        if (ConsumerOf(value) is not IArgumentOperation { Parameter.Ordinal: 1, Parent: IInvocationOperation invocation }
            || !IsInterlockedExchange(invocation, interlocked))
        {
            return false;
        }

        // Arguments are listed in evaluation order, so a named `location1:` need not come first.
        var location = invocation.Arguments.First(a => a.Parameter?.Ordinal == 0).Value;
        return location is IFieldReferenceOperation or IArrayElementReferenceOperation
            or IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out };
    }

    // C# binds no operation to a parenthesized expression, so `(new X())` has to be unwrapped in
    // syntax before it is bound. Parentheses further in are transparent to the operation tree.
    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static IOperation RootOf(IOperation operation)
    {
        while (operation.Parent is { } parent)
            operation = parent;
        return operation;
    }

    // The operation that consumes `operation`, looking through the conversions wrapped around it.
    private static IOperation? ConsumerOf(IOperation operation)
    {
        var consumer = operation.Parent;
        while (consumer is IConversionOperation conversion)
            consumer = conversion.Parent;
        return consumer;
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

    // Follows a local through one method body, matching its references by symbol.
    private sealed class OwnershipAnalysis(IOperation root, SemanticModel semanticModel, INamedTypeSymbol? interlocked)
    {
        // Locals being classified further up the stack. Code that does not compile can feed a
        // local into its own initializer, `Box b = new Box(b);`, which would otherwise recurse
        // without end.
        private readonly HashSet<ILocalSymbol> _inProgress = new(SymbolEqualityComparer.Default);

        public Ownership Classify(ILocalSymbol local)
        {
            if (!_inProgress.Add(local))
                return Ownership.Kept;

            var ownership = Ownership.Kept;
            foreach (var reference in root.Descendants().OfType<ILocalReferenceOperation>())
            {
                if (!SymbolEqualityComparer.Default.Equals(reference.Local, local))
                    continue;

                if (ConsumerOf(reference) is IArgumentOperation { Parent: IObjectCreationOperation creation }
                    && IsOwned(creation))
                {
                    ownership = Ownership.Transferred;
                }
                else if (IsDisposed(reference)
                         || IsDisposalAcknowledged(reference.Syntax, semanticModel)
                         || IsStoredByExchange(reference, interlocked))
                {
                    ownership = Ownership.Released;
                    break;
                }
            }

            _inProgress.Remove(local);
            return ownership;
        }

        // using (x) { }  or  x.Dispose();  or  await x.DisposeAsync();  for a local or a creation.
        // An invocation consumes a value directly only as its receiver; a value passed as an
        // argument, `Dispose(x)` included, is consumed by an IArgumentOperation instead.
        private static bool IsDisposed(IOperation value) => ConsumerOf(value) switch
        {
            IUsingOperation => true,
            IInvocationOperation invocation => invocation.TargetMethod.Name is "Dispose" or "DisposeAsync",
            _ => false,
        };

        // Whether what a creation yields leaves this method's hands: it is returned, stored or
        // disposed, or handed on to a creation or a local of which that holds.
        private bool IsOwned(IObjectCreationOperation creation)
        {
            if (IsDisposed(creation)
                || IsDisposalAcknowledged(creation.Syntax, semanticModel)
                || IsStoredByExchange(creation, interlocked))
            {
                return true;
            }

            return ConsumerOf(creation) switch
            {
                IArgumentOperation { Parent: IObjectCreationOperation outer } => IsOwned(outer),
                IVariableInitializerOperation initializer => IsOwned(DeclaredLocal(initializer)),
                _ => false,
            };
        }

        // `var h = new Holder(s);` passes ownership on when `h` is a using local or when `h` is
        // itself returned, stored, disposed or handed on.
        private bool IsOwned(ILocalSymbol local)
            => local.IsUsing || Classify(local) != Ownership.Kept;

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
