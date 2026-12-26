using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Whether a call returns the instance it was called on, as a fluent call does: a builder's
/// <c>WithX</c>, or <c>ICacheEntry.RegisterPostEvictionCallback</c>. A statement that drops the
/// result of such a call discards nothing, so find_disposable_misuse does not report it as
/// DisposableDiscarded.
/// </summary>
internal static class FluentCall
{
    public static bool ReturnsReceiver(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
        => semanticModel.GetOperation(invocation) is IInvocationOperation call
           && ReturnsReceiver(call, semanticModel.Compilation);

    // A fluent call hands back its receiver, so what a chain discards is the receiver at its
    // start: `w.WithSize(1).WithSize(2)` discards nothing, while `new Widget().WithSize(1)` and
    // `Widget.Create().WithSize(1)` discard the instance they create. The discard is skipped only
    // when the chain starts at an existing value. Every other start, such as `await`, `??`, `?:`,
    // `switch` or `new T()`, may create the instance and stays reported.
    // With `proven`, the source of each call of the chain must show that it is fluent, and no
    // override may run instead.
    public static bool ReturnsReceiver(IInvocationOperation call, Compilation compilation, bool proven = false)
    {
        var receiver = ReceiverOf(call);
        return receiver is not null
               && IsFluent(call, receiver, compilation, proven)
               && IsExistingValue(receiver, compilation, proven);
    }

    // The value a chain of calls starts at, `w` in `w.WithSize(1).WithSize(2)`.
    public static IOperation? StartOf(IInvocationOperation call)
    {
        var start = WithoutConversions(ReceiverOf(call));
        while (start is IInvocationOperation inner)
            start = WithoutConversions(ReceiverOf(inner));
        return start;
    }

    // A local, a parameter, `this`, a static field or property, or a location read, at any depth,
    // off one of those.
    // In `new Holder().Widget` the statement creates the holder, and the widget goes with it.
    private static bool IsExistingValue(IOperation? value, Compilation compilation, bool proven)
    {
        return WithoutConversions(value) switch
        {
            IInvocationOperation inner => ReturnsReceiver(inner, compilation, proven),
            ILocalReferenceOperation or IParameterReferenceOperation => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
            IFieldReferenceOperation field => field.Instance is null || IsExistingValue(field.Instance, compilation, proven),
            IArrayElementReferenceOperation element => IsExistingValue(element.ArrayReference, compilation, proven),
            // A getter or indexer is trusted to return an existing value; one that creates a new
            // instance on each read is missed. `list[^1]` binds to the int indexer; a range binds
            // to a Slice method, which returns a new value, and stays reported.
            IPropertyReferenceOperation property => property.Instance is null || IsExistingValue(property.Instance, compilation, proven),
            IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol } indexer =>
                IsExistingValue(indexer.Instance, compilation, proven),
            _ => false,
        };
    }

    // The instance, or the `this` argument of an extension method in either call form. A static
    // method that is not an extension has no receiver and is never fluent.
    private static IOperation? ReceiverOf(IInvocationOperation call)
    {
        if (call.TargetMethod.IsExtensionMethod)
            return call.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
        return call.TargetMethod.IsStatic ? null : call.Instance;
    }

    private static bool IsFluent(IInvocationOperation call, IOperation receiver, Compilation compilation, bool proven)
    {
        var definition = call.TargetMethod.OriginalDefinition;
        definition = definition.PartialImplementationPart ?? definition;

        if (proven && (definition.DeclaringSyntaxReferences.Length == 0 || MayRunOverride(call.TargetMethod, receiver)))
            return false;

        if (definition.DeclaringSyntaxReferences.Length > 0)
        {
            // A source method is fluent when its own body says so. One declared without a body
            // has nothing to read and stays reported. The body read is the one the call binds
            // to, so a virtual method whose override returns a new instance is missed.
            return definition.DeclaringSyntaxReferences
                .Select(reference => reference.GetSyntax())
                .OfType<MethodDeclarationSyntax>()
                .Any(declaration => (declaration.Body ?? (SyntaxNode?)declaration.ExpressionBody) is not null
                                    && ReturnsOnlyItsReceiver(declaration, definition, compilation));
        }

        // A method from metadata has no body to read. It is taken as fluent when it returns its
        // receiver's type, which is the usual fluent shape. This is a heuristic: a metadata method
        // that returns a NEW instance of its receiver's type looks the same, and its discard is
        // missed. Both types come from the same compilation, so the default comparer is exact.
        var method = call.TargetMethod;
        if (method.IsExtensionMethod
            && SymbolEqualityComparer.Default.Equals(method.ReturnType, method.Parameters[0].Type))
        {
            return true;
        }

        return SymbolEqualityComparer.Default.Equals(method.ReturnType, WithoutConversions(receiver)?.Type);
    }

    // A call on `base` always runs the method it names.
    private static bool MayRunOverride(IMethodSymbol method, IOperation receiver)
        => (method.IsVirtual || method.IsAbstract || method.IsOverride)
           && !method.IsSealed
           && WithoutConversions(receiver) is not ({ Syntax: BaseExpressionSyntax } or { Type.IsSealed: true });

    // Every return of the method's own, not those of a lambda or local function inside it, returns
    // `this`, or for an extension method its `this` parameter, through any casts. An expression
    // body is one implicit return. An iterator's `yield return` hands its value to a new
    // enumerator and does not count. An extension method that writes its `this` parameter, or takes
    // a reference to it, may return another value.
    private static bool ReturnsOnlyItsReceiver(
        MethodDeclarationSyntax declaration, IMethodSymbol definition, Compilation compilation)
    {
        var model = ModelFor(declaration.SyntaxTree, definition, compilation);
        if (model?.GetDeclaredSymbol(declaration) is not IMethodSymbol declared
            || model.GetOperation(declaration) is not { } body)
        {
            return false;
        }

        var thisParameter = declared.IsExtensionMethod ? declared.Parameters[0] : null;
        var returnsAny = false;
        var pending = new Stack<IOperation>();
        pending.Push(body);
        while (pending.TryPop(out var operation))
        {
            if (thisParameter is not null && MayWrite(operation, thisParameter))
                return false;

            if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                if (thisParameter is not null && operation.Descendants().Any(o => MayWrite(o, thisParameter)))
                    return false;
                continue;
            }

            if (operation is IReturnOperation returned)
            {
                if (returned.Kind != OperationKind.Return || !IsReceiver(returned.ReturnedValue, thisParameter))
                    return false;
                returnsAny = true;
            }

            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }

        return returnsAny;
    }

    // Whether `operation` is a reference to `parameter` that is assigned, passed by `ref` or `out`,
    // or bound to a ref local.
    private static bool MayWrite(IOperation operation, IParameterSymbol parameter)
    {
        if (operation is not IParameterReferenceOperation reference
            || !SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter))
        {
            return false;
        }

        var target = operation;
        while (target.Parent is ITupleOperation)
            target = target.Parent;
        return target.Parent is IAssignmentOperation assignment && ReferenceEquals(assignment.Target, target)
               || operation.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }
               || operation.Syntax.Parent is RefExpressionSyntax;
    }

    private static bool IsReceiver(IOperation? value, IParameterSymbol? thisParameter)
    {
        // C# binds no operation to parentheses, so only conversions need looking through.
        return WithoutConversions(value) switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } =>
                thisParameter is null,
            IParameterReferenceOperation parameter =>
                thisParameter is not null && SymbolEqualityComparer.Default.Equals(parameter.Parameter, thisParameter),
            _ => false,
        };
    }

    // The declaration may be in another tree of the scan's compilation, or in a referenced
    // project, whose compilation comes with the reference.
    private static SemanticModel? ModelFor(SyntaxTree tree, IMethodSymbol definition, Compilation compilation)
    {
        if (compilation.ContainsSyntaxTree(tree))
            return compilation.GetSemanticModel(tree);

        return compilation.GetMetadataReference(definition.ContainingAssembly) is CompilationReference reference
               && reference.Compilation.ContainsSyntaxTree(tree)
            ? reference.Compilation.GetSemanticModel(tree)
            : null;
    }

    private static IOperation? WithoutConversions(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;
        return operation;
    }
}
