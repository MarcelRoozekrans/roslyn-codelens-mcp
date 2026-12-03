using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Reads one body's <see cref="IOperation"/> tree for <c>find_allocations</c>: what allocates, which source methods it
/// calls, and which of both run only on a throw path. The rules and the compiler code they follow are listed in the
/// tool's description; each exception below cites the lowering step that makes it, checked against emitted IL.
/// </summary>
internal sealed class AllocationScanner
{
    /// <summary>An allocation found in one body, before it is placed in the walk.</summary>
    internal sealed record Site(string Kind, string Type, SyntaxNode Node, bool Cold);

    /// <summary>A method one body calls, and whether that call is on a throw path.</summary>
    internal sealed record Callee(IMethodSymbol Method, bool Cold);

    private static readonly HashSet<string> MaterializeNames =
        new(StringComparer.Ordinal) { "ToArray", "ToList", "ToDictionary", "ToHashSet", "ToLookup" };

    /// <summary>Enumerable methods that return a cached instance or their source.</summary>
    private static readonly HashSet<string> NonAllocatingLinqNames = new(StringComparer.Ordinal) { "Empty", "AsEnumerable" };

    /// <summary>
    /// Enumerable methods returning IEnumerable&lt;T&gt; whose result may not be its own enumerator: AsEnumerable and
    /// Cast and OfType can return the source, Concat can return one operand, GroupBy builds a Lookup before .NET 9,
    /// and DefaultIfEmpty over an empty source returns a one-element list from .NET 9. Every other one returns an iterator
    /// object, an Iterator&lt;T&gt; or a compiler-generated one, whose first GetEnumerator on its thread returns itself.
    /// </summary>
    private static readonly HashSet<string> LinqNotOwnEnumerator = new(StringComparer.Ordinal) { "AsEnumerable", "Cast", "OfType", "Concat", "GroupBy", "DefaultIfEmpty" };

    private readonly INamedTypeSymbol? _enumerable;
    private readonly INamedTypeSymbol? _span;
    private readonly INamedTypeSymbol? _readOnlySpan;
    private readonly INamedTypeSymbol? _range;
    private readonly HashSet<INamedTypeSymbol> _nonAllocatingSliceTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _emptyAsArrayInterfaces = new(SymbolEqualityComparer.Default);
    private readonly IMethodSymbol? _objectToString;
    private readonly bool _hasArrayEmpty;
    private readonly bool _hasCreateSpan;
    private readonly bool _hasInlineArrays;

    public AllocationScanner(Compilation compilation)
    {
        _enumerable = compilation.GetTypeByMetadataName("System.Linq.Enumerable");
        _span = compilation.GetTypeByMetadataName("System.Span`1");
        _readOnlySpan = compilation.GetTypeByMetadataName("System.ReadOnlySpan`1");
        _range = compilation.GetTypeByMetadataName("System.Range");
        _objectToString = compilation.ObjectType.GetMembers(nameof(ToString))
            .OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Parameters.Length == 0);
        _hasArrayEmpty = compilation.GetSpecialType(SpecialType.System_Array).GetMembers("Empty").Length > 0;
        _hasCreateSpan = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeHelpers")
            ?.GetMembers("CreateSpan").Length > 0;
        _hasInlineArrays = compilation.SupportsRuntimeCapability(RuntimeCapability.InlineArrayTypes);

        // Slicing these returns a view, not a copy. Only the core library's are trusted: a type of the same name from
        // another assembly is user code.
        var coreLibrary = compilation.ObjectType.ContainingAssembly;
        foreach (var name in new[] { "System.Span`1", "System.ReadOnlySpan`1", "System.Memory`1", "System.ReadOnlyMemory`1", "System.ArraySegment`1" })
        {
            if (compilation.GetTypeByMetadataName(name) is { } type
                && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, coreLibrary))
            {
                _nonAllocatingSliceTypes.Add(type);
            }
        }

        // An empty collection expression of these is Array.Empty<T>(); ICollection<T> and IList<T> get a new List<T>.
        foreach (var name in new[] { "System.Collections.Generic.IEnumerable`1", "System.Collections.Generic.IReadOnlyCollection`1", "System.Collections.Generic.IReadOnlyList`1" })
        {
            if (compilation.GetTypeByMetadataName(name) is { } type)
                _emptyAsArrayInterfaces.Add(type);
        }
    }

    /// <summary>
    /// Scans <paramref name="body"/>, part of <paramref name="method"/>, adding to <paramref name="sites"/> and
    /// <paramref name="callees"/>.
    /// </summary>
    public void Scan(
        IOperation body,
        SemanticModel model,
        IMethodSymbol method,
        List<Site> sites,
        List<Callee> callees)
    {
        var context = new BodyContext(model, method, sites, callees,
            ((CSharpParseOptions)model.SyntaxTree.Options).LanguageVersion, new BodyIndex(body));
        Visit(body, context);
    }

    /// <summary>
    /// Iterators allocate when called. Async methods, whatever they return, box their state machine on the first
    /// await that doesn't complete synchronously, and Task&lt;T&gt; may allocate its result. The site is the declaration.
    /// </summary>
    public static void ScanSignature(IMethodSymbol method, SyntaxNode declaration, List<Site> sites)
    {
        if (method.IsIterator)
            sites.Add(new Site(AllocationKinds.Iterator, TypeName(method.ReturnType), declaration, Cold: false));
        else if (method.IsAsync)
            sites.Add(new Site(AllocationKinds.AsyncStateMachine, TypeName(method.ReturnType), declaration, Cold: false));
    }

    /// <param name="InColdFunction">
    /// Set inside a local function that runs only on throw paths, where everything is cold.
    /// </param>
    private sealed record BodyContext(
        SemanticModel Model,
        IMethodSymbol Method,
        List<Site> Sites,
        List<Callee> Callees,
        LanguageVersion LanguageVersion,
        BodyIndex Index,
        bool InColdFunction = false);

    /// <summary>What every context of one body's scan shares: the throw-path cache and the uses of its local functions.</summary>
    private sealed class BodyIndex(IOperation root)
    {
        private Dictionary<IMethodSymbol, List<IOperation>>? _localFunctionUses;

        public ColdPath ColdPath { get; } = new();

        /// <summary>The calls of a local function and its conversions to a delegate, anywhere in the body.</summary>
        public IReadOnlyList<IOperation> UsesOf(IMethodSymbol localFunction)
        {
            if (_localFunctionUses is null)
            {
                _localFunctionUses = new Dictionary<IMethodSymbol, List<IOperation>>(SymbolEqualityComparer.Default);
                foreach (var operation in Descendants(root))
                {
                    var target = operation switch
                    {
                        IInvocationOperation invocation => invocation.TargetMethod,
                        IMethodReferenceOperation reference => reference.Method,
                        _ => null,
                    };
                    if (target is not { MethodKind: MethodKind.LocalFunction })
                        continue;
                    if (!_localFunctionUses.TryGetValue(target.OriginalDefinition, out var uses))
                        _localFunctionUses[target.OriginalDefinition] = uses = [];
                    uses.Add(operation);
                }
            }

            return _localFunctionUses.TryGetValue(localFunction.OriginalDefinition, out var found) ? found : [];
        }
    }

    private void Visit(IOperation operation, BodyContext context)
    {
        // The operand of nameof is never evaluated.
        if (operation is INameOfOperation)
            return;

        // A lambda or local function is scanned where it is written, but runs where it is invoked. A lambda's delegate
        // may be invoked anywhere, so its body is cold only by its own throw paths.
        if (operation is IAnonymousFunctionOperation)
            context = context with { InColdFunction = false };
        else if (operation is ILocalFunctionOperation localFunction)
            context = context with { InColdFunction = IsColdLocalFunction(localFunction, context) };

        // A lambda converted to an expression tree builds Expression objects; its body is data and never runs here.
        // What it captures is hoisted into a frame like a closure's, so the same throw-path rule applies.
        if (operation is IConversionOperation { Operand: IAnonymousFunctionOperation treeLambda, Type: { TypeKind: not TypeKind.Delegate } treeType } tree)
        {
            var captured = new List<ISymbol>();
            Captures(treeLambda.Body, treeLambda.Symbol, context.Model, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), captured);
            var cold = captured.Count == 0 && (context.InColdFunction || context.Index.ColdPath.IsCold(tree.Operand));
            context.Sites.Add(new Site(AllocationKinds.Object, TypeName(treeType), tree.Operand.Syntax, cold));
            return;
        }

        Inspect(operation, context);

        foreach (var child in operation.ChildOperations)
            Visit(child, context);
    }

    private void Inspect(IOperation operation, BodyContext context)
    {
        if (!InspectCreation(operation, context))
            InspectOther(operation, context);
    }

    /// <summary>The operations that create an object or an array. False when <paramref name="operation"/> is none.</summary>
    private bool InspectCreation(IOperation operation, BodyContext context)
    {
        switch (operation)
        {
            case IObjectCreationOperation creation:
                if (creation.Type is { IsValueType: false, TypeKind: not TypeKind.Error } created)
                    AddSite(context, AllocationKinds.Object, created, creation);
                AddCallee(context, creation.Constructor, creation);
                break;

            case IAnonymousObjectCreationOperation anonymous when anonymous.Type is not null:
                AddSite(context, AllocationKinds.Object, anonymous.Type, anonymous);
                break;

            case ITypeParameterObjectCreationOperation { Type: { IsValueType: false } parameterType } typeParameterCreation:
                // new T() without a struct constraint: Activator.CreateInstance<T>, which allocates for a class.
                AddSite(context, AllocationKinds.Object, parameterType, typeParameterCreation);
                break;

            case IWithOperation { Type: { IsReferenceType: true } recordType } with:
                AddSite(context, AllocationKinds.Object, recordType, with);
                break;

            case IConversionOperation conversion:
                InspectConversion(conversion, context);
                break;

            case IArrayCreationOperation array:
                if (!IsEmptyParamsArray(array) && !IsConstantSpanData(array) && array.Type is not null)
                    AddSite(context, AllocationKinds.Array, array.Type, array);
                break;

            case ICollectionExpressionOperation collection:
                if (collection.Type is not null && CollectionExpressionAllocates(collection))
                    AddSite(context, AllocationKinds.Array, collection.Type, collection);
                AddCallee(context, collection.ConstructMethod as IMethodSymbol, collection);
                break;

            default:
                return false;
        }

        return true;
    }

    private void InspectOther(IOperation operation, BodyContext context)
    {
        switch (operation)
        {
            case IInvocationOperation invocation:
                InspectInvocation(invocation, context);
                break;

            case IDelegateCreationOperation delegateCreation:
                InspectDelegateCreation(delegateCreation, context);
                break;

            // The state machine or iterator is allocated where the function is invoked, not where it is written: a
            // lambda's is never on a throw path by its position, a local function's only when it runs only on them.
            case IAnonymousFunctionOperation lambda when lambda.Symbol.IsAsync:
                context.Sites.Add(new Site(AllocationKinds.AsyncStateMachine, TypeName(lambda.Symbol.ReturnType), lambda.Syntax, Cold: false));
                break;

            case ILocalFunctionOperation localFunction:
                if (localFunction.Symbol.IsIterator)
                    context.Sites.Add(new Site(AllocationKinds.Iterator, TypeName(localFunction.Symbol.ReturnType), localFunction.Syntax, context.InColdFunction));
                else if (localFunction.Symbol.IsAsync)
                    context.Sites.Add(new Site(AllocationKinds.AsyncStateMachine, TypeName(localFunction.Symbol.ReturnType), localFunction.Syntax, context.InColdFunction));
                break;

            case IBinaryOperation binary:
                AddCallee(context, binary.OperatorMethod, binary);
                if (IsStringConcatenation(binary) && !binary.ConstantValue.HasValue && !IsPartOfReportedConcatenation(binary))
                    AddSite(context, AllocationKinds.String, binary.Type!, binary);
                break;

            case ICompoundAssignmentOperation compound:
                AddCallee(context, compound.OperatorMethod, compound);
                if (compound is { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, Type.SpecialType: SpecialType.System_String })
                    AddSite(context, AllocationKinds.String, compound.Type, compound);
                break;

            case IInterpolatedStringOperation interpolated:
                InspectInterpolatedString(interpolated, context);
                break;

            case IImplicitIndexerReferenceOperation implicitIndexer:
                InspectImplicitIndexer(implicitIndexer, context);
                break;

            case IArrayElementReferenceOperation element when element.Type is not null && element.Indices.Any(IsRange):
                // a[1..] is RuntimeHelpers.GetSubArray, a new array.
                AddSite(context, AllocationKinds.RangeCopy, element.Type, element);
                break;

            case IForEachLoopOperation forEach:
                InspectForEach(forEach, context);
                break;

            default:
                InspectCallee(operation, context);
                break;
        }
    }

    /// <summary>Operations that allocate nothing themselves but call a method that may.</summary>
    private static void InspectCallee(IOperation operation, BodyContext context)
    {
        switch (operation)
        {
            case IUnaryOperation unary:
                AddCallee(context, unary.OperatorMethod, unary);
                break;

            case IIncrementOrDecrementOperation increment:
                AddCallee(context, increment.OperatorMethod, increment);
                break;

            case IPropertyReferenceOperation property:
                InspectPropertyReference(property, context);
                break;

            case IEventAssignmentOperation { EventReference: IEventReferenceOperation eventReference } eventAssignment:
                AddCallee(context, eventAssignment.Adds ? eventReference.Event.AddMethod : eventReference.Event.RemoveMethod, eventAssignment);
                break;

            case IAwaitOperation { Syntax: AwaitExpressionSyntax awaitSyntax } awaitOperation:
                var awaitInfo = context.Model.GetAwaitExpressionInfo(awaitSyntax);
                AddCallee(context, awaitInfo.GetAwaiterMethod, awaitOperation);
                AddCallee(context, awaitInfo.IsCompletedProperty?.GetMethod, awaitOperation);
                AddCallee(context, awaitInfo.GetResultMethod, awaitOperation);
                break;

            case IDeconstructionAssignmentOperation { Syntax: AssignmentExpressionSyntax assignmentSyntax } deconstruction:
                AddCallee(context, context.Model.GetDeconstructionInfo(assignmentSyntax).Method, deconstruction);
                break;

            case IRecursivePatternOperation recursivePattern:
                AddCallee(context, recursivePattern.DeconstructSymbol as IMethodSymbol, recursivePattern);
                break;
        }
    }

    private void InspectConversion(IConversionOperation conversion, BodyContext context)
    {
        AddCallee(context, conversion.OperatorMethod, conversion);

        if (conversion.GetConversion().IsBoxing
            && conversion.Operand.Type is { } boxed
            && !IsConcatenationOperandWithOwnToString(conversion, boxed))
        {
            AddSite(context, AllocationKinds.Boxing, boxed, conversion);
        }
    }

    private void InspectInvocation(IInvocationOperation invocation, BodyContext context)
    {
        var target = invocation.TargetMethod;

        // A local function's body is part of the method being scanned; it is not a separate callee.
        if (target.MethodKind != MethodKind.LocalFunction)
            AddCallee(context, target, invocation);

        // base.ToString() in a struct: the receiver is typed ValueType, but `this` is boxed for the call.
        if (invocation.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true }
            && context.Method.ContainingType is { IsValueType: true } structType
            && IsDeclaredOnObjectValueTypeOrEnum(target))
        {
            AddSite(context, AllocationKinds.Boxing, structType, invocation);
            return;
        }

        if (IsEnumerableMethod(target) && !NonAllocatingLinqNames.Contains(target.Name))
        {
            var kind = MaterializeNames.Contains(target.Name) ? AllocationKinds.Materialize : AllocationKinds.Linq;
            AddSite(context, kind, $"System.Linq.Enumerable.{target.Name}", invocation);
        }

        // A method declared on object, ValueType or Enum, called on a struct it doesn't override it in: the receiver
        // is boxed, by a box instruction or by the constrained call. A type parameter is left out: whether the actual
        // type overrides the method is not known here. Those three are named because an extension block is also a
        // reference type to Roslyn, and its members take the struct as it is.
        if (invocation.Instance?.Type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } receiverType
            && IsDeclaredOnObjectValueTypeOrEnum(target))
        {
            AddSite(context, AllocationKinds.Boxing, receiverType, invocation);
        }
    }

    private static bool IsDeclaredOnObjectValueTypeOrEnum(IMethodSymbol method)
        => method.ContainingType?.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum;

    /// <summary>
    /// The local function runs only on throw paths: it is never converted to a delegate, which may be invoked anywhere
    /// later, it is called at least once other than directly from its own body, and each such call is on a throw
    /// path, either by its position in the innermost function around it or by being directly in the cold function that
    /// declares this one. A call from inside another lambda or local function, its own nested ones included, counts
    /// only by its position there: such a function may run later.
    /// </summary>
    private static bool IsColdLocalFunction(ILocalFunctionOperation localFunction, BodyContext context)
    {
        var declaringFunction = ColdPath.EnclosingFunction(localFunction);
        var called = false;
        foreach (var use in context.Index.UsesOf(localFunction.Symbol))
        {
            if (use is IMethodReferenceOperation)
                return false;
            if (ColdPath.EnclosingFunction(use) == localFunction)
                continue;

            var cold = context.Index.ColdPath.IsCold(use)
                       || (context.InColdFunction && ColdPath.EnclosingFunction(use) == declaringFunction);
            if (!cold)
                return false;
            called = true;
        }

        return called;
    }

    private void InspectDelegateCreation(IDelegateCreationOperation creation, BodyContext context)
    {
        var delegateType = creation.Type!;
        switch (creation.Target)
        {
            case IMethodReferenceOperation methodReference:
                // The delegate's target runs when the delegate is invoked; it is followed like a call. Like a lambda's
                // body, it is not put on a throw path by where the delegate is made, as the delegate may be invoked
                // after that path ends; a [DoesNotReturn] target still is. A local function is part of this body.
                if (methodReference.Method.MethodKind != MethodKind.LocalFunction)
                    context.Callees.Add(new Callee(methodReference.Method, ColdPath.DoesNotReturn(methodReference.Method)));

                if (!IsCachedMethodGroup(creation, methodReference, context))
                {
                    // A non-static local function's delegate carries the frame of the variables it captures.
                    var variables = new List<ISymbol>();
                    if (methodReference.Method is { MethodKind: MethodKind.LocalFunction, IsStatic: false } localFunction
                        && LocalFunctionBody(localFunction, context.Model) is { } localBody)
                    {
                        Captures(localBody, localFunction, context.Model, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), variables);
                    }

                    AddClosureSite(context, delegateType, creation, variables);
                }

                // The delegate's target is an object: a struct receiver is boxed.
                if (!methodReference.Method.IsStatic
                    && methodReference.Instance?.Type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } receiverType)
                {
                    AddSite(context, AllocationKinds.Boxing, receiverType, methodReference);
                }

                break;

            case IAnonymousFunctionOperation lambda:
                // ClosureConversion.cs gives a lambda that captures nothing a singleton frame and caches its delegate,
                // except in a static constructor or a generic local function. A static lambda can't capture (CS8820)
                // but follows the same caching rule. Every lambda in a static constructor is reported, although one
                // nested in another lambda there is cached.
                var captured = new List<ISymbol>();
                var captures = !lambda.Symbol.IsStatic
                               && Captures(lambda.Body, lambda.Symbol, context.Model, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), captured);
                if (captures || context.Method.MethodKind == MethodKind.StaticConstructor || IsInGenericLocalFunction(lambda.Symbol))
                    AddClosureSite(context, delegateType, creation, captured);
                break;

            default:
                // new D(existing): a new delegate wrapping the existing one.
                AddSite(context, AllocationKinds.Closure, delegateType, creation);
                break;
        }
    }

    /// <summary>
    /// LocalRewriter_Conversion.cs, case ConversionKind.MethodGroup: from C# 11 a method group conversion to a static
    /// method that is not an extension method on a receiver is cached in a static field, outside a static constructor.
    /// An explicit <c>new D(M)</c> is a delegate creation expression, not a conversion, and is never cached.
    /// A non-static local function is never static, so its delegates are new each time. DelegateCacheRewriter.CanRewrite
    /// declines an extension method only when it was called on a receiver; <c>StringExt.Twice</c> is cached.
    /// </summary>
    private static bool IsCachedMethodGroup(IDelegateCreationOperation creation, IMethodReferenceOperation methodReference, BodyContext context)
        => creation.Syntax is not BaseObjectCreationExpressionSyntax
           && context.LanguageVersion >= LanguageVersion.CSharp11
           && context.Method.MethodKind != MethodKind.StaticConstructor
           && methodReference.Method.IsStatic
           && methodReference.Instance is null
           && methodReference.Method.MethodKind != MethodKind.ReducedExtension;

    /// <summary>
    /// A closure's frame is allocated where the captured variables' scope begins, not at the lambda, and for a
    /// parameter that is every call. Where that scope begins is not modeled, so a closure that captures a local or a
    /// parameter is never on a throw path. One that captures only <c>this</c>, or nothing, is just its delegate.
    /// </summary>
    private static void AddClosureSite(BodyContext context, ITypeSymbol delegateType, IOperation creation, List<ISymbol> captured)
    {
        var cold = captured.Count == 0 && (context.InColdFunction || context.Index.ColdPath.IsCold(creation));
        context.Sites.Add(new Site(AllocationKinds.Closure, TypeName(delegateType), creation.Syntax, cold));
    }

    /// <summary>
    /// ClosureConversion caches a lambda's delegate only when its lowered method is not generic, and that method takes
    /// the type parameters of every local function around it.
    /// </summary>
    private static bool IsInGenericLocalFunction(IMethodSymbol lambda)
    {
        for (var container = lambda.ContainingSymbol; container is IMethodSymbol method; container = method.ContainingSymbol)
        {
            if (method is { MethodKind: MethodKind.LocalFunction, IsGenericMethod: true })
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="body"/>, the body of <paramref name="function"/>, reads or writes a local or parameter
    /// declared outside it, uses <c>this</c>, or calls or converts a non-static local function declared outside it
    /// that captures. Those are the closures ClosureConversion.cs cannot lower to a singleton frame. The captured
    /// locals and parameters are added to <paramref name="captured"/>. A const local is a literal after lowering, and
    /// the operand of nameof is not evaluated: neither captures.
    /// </summary>
    private static bool Captures(IOperation body, IMethodSymbol function, SemanticModel model, HashSet<IMethodSymbol> visiting, List<ISymbol> captured)
    {
        if (!visiting.Add(function))
            return false;

        var captures = false;
        foreach (var operation in Descendants(body))
        {
            switch (operation)
            {
                case ILocalReferenceOperation { Local: { IsConst: false } local } when !IsOwnedBy(local.ContainingSymbol, function):
                    captured.Add(local);
                    captures = true;
                    break;
                case IParameterReferenceOperation { Parameter: var parameter } when !IsOwnedBy(parameter.ContainingSymbol, function):
                    captured.Add(parameter);
                    captures = true;
                    break;
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                    captures = true;
                    break;
                case IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call
                    when LocalFunctionCaptures(call.TargetMethod, function, model, visiting, captured):
                    captures = true;
                    break;
                case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference
                    when LocalFunctionCaptures(reference.Method, function, model, visiting, captured):
                    captures = true;
                    break;
            }
        }

        return captures;
    }

    private static bool LocalFunctionCaptures(
        IMethodSymbol localFunction, IMethodSymbol caller, SemanticModel model, HashSet<IMethodSymbol> visiting, List<ISymbol> captured)
    {
        // A local function declared inside the caller is part of its body, already scanned; a static one can't capture.
        if (localFunction.IsStatic || IsOwnedBy(localFunction.ContainingSymbol, caller))
            return false;

        return LocalFunctionBody(localFunction, model) is { } body && Captures(body, localFunction, model, visiting, captured);
    }

    /// <summary>A local function is declared in the body that uses it, so in the same syntax tree.</summary>
    private static IOperation? LocalFunctionBody(IMethodSymbol localFunction, SemanticModel model)
    {
        foreach (var reference in localFunction.DeclaringSyntaxReferences)
        {
            if (model.GetOperation(reference.GetSyntax()) is ILocalFunctionOperation { Body: { } body })
                return body;
        }

        return null;
    }

    /// <summary>The symbol is <paramref name="function"/> or declared inside it, at any depth.</summary>
    private static bool IsOwnedBy(ISymbol container, IMethodSymbol function)
    {
        var current = container;
        while (current is IMethodSymbol && !SymbolEqualityComparer.Default.Equals(current, function))
            current = current.ContainingSymbol;
        return SymbolEqualityComparer.Default.Equals(current, function);
    }

    /// <summary>The operations under <paramref name="root"/>, without the operand of a nameof, which is never evaluated.</summary>
    private static IEnumerable<IOperation> Descendants(IOperation root)
    {
        var stack = new Stack<IOperation>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            if (current is INameOfOperation)
                continue;
            foreach (var child in current.ChildOperations)
                stack.Push(child);
        }
    }

    private void InspectInterpolatedString(IInterpolatedStringOperation interpolated, BodyContext context)
    {
        if (interpolated.ConstantValue.HasValue)
            return;

        // $"a{x}" + $"b{y}" bound to a handler is an addition of interpolated strings, then the handler creation.
        var parent = interpolated.Parent;
        while (parent is IInterpolatedStringAdditionOperation addition)
            parent = addition.Parent;

        switch (parent)
        {
            // Bound to a handler, such as StringBuilder.Append's or a logger's: no string is built.
            case IInterpolatedStringHandlerCreationOperation:
                return;
            // Part of a concatenation, which is reported once for the whole expression.
            case IBinaryOperation parentBinary when IsStringConcatenation(parentBinary):
                return;
            case ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }:
                return;
            // FormattableString or IFormattable: FormattableStringFactory.Create, an object and an argument array. A
            // conversion of the string to object is a plain reference conversion, and the string is the allocation.
            case IConversionOperation { Type: { } formattable } conversion when conversion.GetConversion().IsInterpolatedString:
                AddSite(context, AllocationKinds.String, formattable, conversion);
                return;
        }

        // Not bound to a handler and not converted: a string.
        AddSite(context, AllocationKinds.String, interpolated.Type!, interpolated);
    }

    private static void InspectPropertyReference(IPropertyReferenceOperation property, BodyContext context)
        => AddAccessorCallees(context, property.Property, property);

    /// <summary>
    /// The accessors a use of a property or indexer calls: the getter to read it, the setter to write it, both for a
    /// compound assignment. A ref-returning one has only a getter, which returns the storage that is read or written.
    /// </summary>
    private static void AddAccessorCallees(BodyContext context, IPropertySymbol property, IOperation reference)
    {
        var (reads, writes) = property.ReturnsByRef || property.ReturnsByRefReadonly ? (true, false) : PropertyUse(reference);
        if (reads)
            AddCallee(context, property.GetMethod, reference);
        if (writes)
            AddCallee(context, property.SetMethod, reference);
    }

    private static (bool Reads, bool Writes) PropertyUse(IOperation reference)
    {
        var current = reference;
        while (current.Parent is ITupleOperation tuple)
            current = tuple;

        return current.Parent switch
        {
            IDeconstructionAssignmentOperation deconstruction when deconstruction.Target == current => (false, true),
            ISimpleAssignmentOperation { IsRef: false } simple when simple.Target == current => (false, true),
            IAssignmentOperation assignment when assignment.Target == current => (true, true),
            IIncrementOrDecrementOperation => (true, true),
            _ => (true, false),
        };
    }

    private void InspectImplicitIndexer(IImplicitIndexerReferenceOperation indexer, BodyContext context)
    {
        if (IsRange(indexer.Argument))
        {
            // s[1..] is string.Substring; a Slice in source is followed instead of reported; a Slice from compiled code
            // copies unless its type is one of the core library's views.
            if (indexer.Instance.Type?.SpecialType == SpecialType.System_String)
            {
                AddSite(context, AllocationKinds.RangeCopy, indexer.Instance.Type, indexer);
                return;
            }

            if (indexer.IndexerSymbol is IMethodSymbol slice && !IsInSource(slice)
                && !_nonAllocatingSliceTypes.Contains(slice.ContainingType.OriginalDefinition)
                && indexer.Type is not null)
            {
                AddSite(context, AllocationKinds.RangeCopy, indexer.Type, indexer);
            }
        }

        switch (indexer.IndexerSymbol)
        {
            case IMethodSymbol method:
                AddCallee(context, method, indexer);
                break;
            case IPropertySymbol property:
                AddAccessorCallees(context, property, indexer);
                break;
        }

        // Count or Length is read to turn ^i into an index, whether the element is read or written.
        if (indexer.LengthSymbol is IPropertySymbol length)
            AddCallee(context, length.GetMethod, indexer);
    }

    private void InspectForEach(IForEachLoopOperation forEach, BodyContext context)
    {
        var info = context.Model.GetForEachStatementInfo((CommonForEachStatementSyntax)forEach.Syntax);
        AddCallee(context, info.GetEnumeratorMethod, forEach);
        AddCallee(context, info.MoveNextMethod, forEach);
        AddCallee(context, info.CurrentProperty?.GetMethod, forEach);
        AddCallee(context, info.DisposeMethod, forEach);

        // The compiler lowers foreach over an array or a string to an index loop, whatever GetEnumerator binds to.
        var collection = forEach.Collection;
        while (collection is IConversionOperation { IsImplicit: true } implicitConversion)
            collection = implicitConversion.Operand;
        if (collection.Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_String } || IsOwnFirstEnumerator(collection))
            return;

        if (info.GetEnumeratorMethod?.ReturnType is { TypeKind: TypeKind.Interface } enumeratorType)
            AddSite(context, AllocationKinds.EnumeratorBoxing, enumeratorType, forEach.Collection);
    }

    /// <summary>
    /// A foreach directly over a call that returns an iterator: a source iterator method, sync or async, or a LINQ
    /// operator other than <see cref="LinqNotOwnEnumerator"/>. The first GetEnumerator on the creating thread returns
    /// the iterator itself, already reported as iterator or linq.
    /// </summary>
    private bool IsOwnFirstEnumerator(IOperation collection)
    {
        if (collection is not IInvocationOperation { TargetMethod: var target })
            return false;

        // A virtual iterator may be overridden by a method that returns, for example, a List.
        var method = target.ReducedFrom ?? target;
        if (method.IsIterator)
            return !method.IsVirtual && !method.IsOverride;

        return IsEnumerableMethod(method)
               && method.ReturnType.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
               && !LinqNotOwnEnumerator.Contains(method.Name);
    }

    /// <summary>
    /// LocalRewriter_StringConcat.cs, ConvertConcatExprToString: the boxing of an operand is undone, and a struct
    /// that declares its own ToString override has that method called directly. A struct without one, an enum, and a
    /// type parameter are still boxed, by the constrained call or a box instruction.
    /// </summary>
    private bool IsConcatenationOperandWithOwnToString(IConversionOperation conversion, ITypeSymbol operandType)
    {
        var isOperand = conversion.Parent switch
        {
            IBinaryOperation binary => IsStringConcatenation(binary),
            ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, Type.SpecialType: SpecialType.System_String } compound
                => compound.Value == conversion,
            _ => false,
        };

        if (!isOperand || !operandType.IsValueType || operandType.TypeKind == TypeKind.TypeParameter || _objectToString is null)
            return false;

        foreach (var member in operandType.GetMembers(nameof(ToString)))
        {
            if (member is IMethodSymbol { Parameters.Length: 0, IsOverride: true } toString)
            {
                var root = toString;
                while (root.OverriddenMethod is { } overridden)
                    root = overridden;
                if (SymbolEqualityComparer.Default.Equals(root.OriginalDefinition, _objectToString))
                    return true;
            }
        }

        return false;
    }

    private static bool IsStringConcatenation(IBinaryOperation binary)
        => binary is { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, Type.SpecialType: SpecialType.System_String };

    /// <summary>A concatenation inside another, or inside a string <c>+=</c>, is one string.Concat call.</summary>
    private static bool IsPartOfReportedConcatenation(IBinaryOperation binary)
        => binary.Parent switch
        {
            IBinaryOperation parent => IsStringConcatenation(parent),
            ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, Type.SpecialType: SpecialType.System_String } compound
                => compound.Value == binary,
            _ => false,
        };

    /// <summary><c>M()</c> for <c>M(params T[])</c> passes <c>Array.Empty&lt;T&gt;()</c> when it exists.</summary>
    private bool IsEmptyParamsArray(IArrayCreationOperation array)
        => _hasArrayEmpty
           && array.IsImplicit
           && array.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray }
           && array.Initializer is { ElementValues.Length: 0 };

    /// <summary>
    /// <c>ReadOnlySpan&lt;byte&gt; P =&gt; new byte[] { 1, 2 }</c>: an array of constants converted to a ReadOnlySpan is
    /// emitted as static data. Byte-sized elements always are; wider primitives and enums only through
    /// RuntimeHelpers.CreateSpan. Anything else is reported, although newer compilers cache some of it too.
    /// </summary>
    private bool IsConstantSpanData(IArrayCreationOperation array)
    {
        if (array.Parent is not IConversionOperation { IsImplicit: true, Type: INamedTypeSymbol target }
            || !SymbolEqualityComparer.Default.Equals(target.OriginalDefinition, _readOnlySpan)
            || array.Type is not IArrayTypeSymbol { Rank: 1, ElementType: var element }
            || array.Initializer is null
            || !array.Initializer.ElementValues.All(v => v.ConstantValue.HasValue))
        {
            return false;
        }

        return IsStaticDataElement(element);
    }

    /// <summary>The element types a constant ReadOnlySpan can be emitted as static data for.</summary>
    private bool IsStaticDataElement(ITypeSymbol element)
    {
        var special = element.TypeKind == TypeKind.Enum && element is INamedTypeSymbol { EnumUnderlyingType: { } underlying }
            ? underlying.SpecialType
            : element.SpecialType;

        return special switch
        {
            SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Boolean => true,
            SpecialType.System_Char or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double => _hasCreateSpan,
            _ => false,
        };
    }

    /// <summary>
    /// A Span or ReadOnlySpan target with plain elements uses an inline array on the stack when the runtime supports
    /// inline arrays; one that would escape is error CS9203. Without that support, as on netstandard2.0, the compiler
    /// builds an array and warns CS9208, except for a ReadOnlySpan of constants, which LocalRewriter_CollectionExpression
    /// checks first and emits as static data, as for an array of constants. A spread element needs an array of unknown
    /// length. An empty collection expression is a default span, or Array.Empty for an array or a read-only interface.
    /// </summary>
    private bool CollectionExpressionAllocates(ICollectionExpressionOperation collection)
    {
        var type = collection.Type!;
        var definition = type.OriginalDefinition;
        if (SymbolEqualityComparer.Default.Equals(definition, _span) || SymbolEqualityComparer.Default.Equals(definition, _readOnlySpan))
        {
            if (collection.Elements.Any(e => e is ISpreadOperation))
                return true;
            if (_hasInlineArrays || collection.Elements.Length == 0)
                return false;
            return !(SymbolEqualityComparer.Default.Equals(definition, _readOnlySpan)
                     && type is INamedTypeSymbol { TypeArguments: [var element] }
                     && collection.Elements.All(e => e.ConstantValue.HasValue)
                     && IsStaticDataElement(element));
        }

        if (collection.Elements.Length == 0)
        {
            if (type is IArrayTypeSymbol)
                return false;
            if (definition is INamedTypeSymbol named && _emptyAsArrayInterfaces.Contains(named))
                return false;
        }

        return true;
    }

    private bool IsEnumerableMethod(IMethodSymbol method)
    {
        var definition = (method.ReducedFrom ?? method).ContainingType?.OriginalDefinition;
        return _enumerable is not null && SymbolEqualityComparer.Default.Equals(definition, _enumerable);
    }

    private bool IsRange(IOperation operation)
        => _range is not null && SymbolEqualityComparer.Default.Equals(operation.Type, _range);

    internal static bool IsInSource(IMethodSymbol method)
        => method.Locations.Any(l => l.IsInSource);

    private static void AddSite(BodyContext context, string kind, ITypeSymbol type, IOperation at)
        => AddSite(context, kind, TypeName(type), at);

    private static void AddSite(BodyContext context, string kind, string type, IOperation at)
        => context.Sites.Add(new Site(kind, type, at.Syntax, context.InColdFunction || context.Index.ColdPath.IsCold(at)));

    /// <summary>A [DoesNotReturn] method only runs on its way to a throw, so the whole callee is cold.</summary>
    private static void AddCallee(BodyContext context, IMethodSymbol? method, IOperation at)
    {
        if (method is not null)
        {
            context.Callees.Add(new Callee(method,
                context.InColdFunction || context.Index.ColdPath.IsCold(at) || ColdPath.DoesNotReturn(method)));
        }
    }

    internal static string TypeName(ITypeSymbol type) => type.ToDisplayString();
}
