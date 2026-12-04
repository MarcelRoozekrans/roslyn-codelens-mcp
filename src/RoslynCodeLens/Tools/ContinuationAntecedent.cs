using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Recognises a blocking read — <c>t.Result</c>, <c>t.Wait(...)</c> or
/// <c>t.GetAwaiter().GetResult()</c> — of the antecedent a <c>ContinueWith</c> continuation is
/// handed. The continuation runs after the antecedent has completed, so the read never blocks, and
/// find_async_violations must not report it.
/// </summary>
/// <remarks>
/// <para>
/// The receiver, through parentheses, casts and <c>!</c>, must be a parameter of type <c>Task</c> or
/// <c>Task&lt;TResult&gt;</c> that is one of the following. A cast that calls a user-defined
/// conversion may return another task, so neither the receiver nor a helper's argument is followed
/// through one.
/// </para>
/// <list type="bullet">
/// <item>the first parameter of a lambda or anonymous method passed as the continuation of the
/// framework's <c>Task.ContinueWith</c> or <c>Task&lt;TResult&gt;.ContinueWith</c>, any overload. A
/// lambda nested in it may read the parameter too, since the antecedent stays complete.</item>
/// <item>a parameter of a private method or a local function, not an extension method nor a member
/// of a C# 14 extension block, referenced at least once, whose every reference in its containing
/// type hands that parameter such a continuation's antecedent: a method group passed as such a
/// continuation, when the parameter is the first, or a call whose argument for that parameter,
/// named or positional, is the antecedent. An argument left to its default value, and any other
/// reference, a <c>nameof</c> included, decline it. A method that is not private may be called
/// from anywhere and is not analysed.</item>
/// </list>
/// <para>
/// The parameter must not be assigned or passed by ref or out anywhere in its lambda or method,
/// nested lambdas included, or it may hold another task by the time it is read.
/// </para>
/// </remarks>
internal static class ContinuationAntecedent
{
    /// <summary>
    /// True when <paramref name="node"/> is a <c>.Result</c>, <c>.Wait(...)</c> or
    /// <c>.GetResult()</c> whose task is a continuation's antecedent.
    /// </summary>
    public static bool IsBlockingReadOfAntecedent(SyntaxNode node, SemanticModel model)
    {
        var (receiver, throughAwaiter) = node switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Result" } result => (result.Expression, false),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Wait" } wait } => (wait.Expression, false),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetResult" } getResult } => (getResult.Expression, true),
            _ => ((ExpressionSyntax?)null, false),
        };
        if (receiver is null)
            return false;

        // Resolved only once the syntax matches, since this runs for every node of every body.
        var types = TaskTypes.From(model.Compilation);
        var task = throughAwaiter ? AwaitedTask(receiver, model, types) : receiver;
        return task is not null && IsAntecedent(task, model, types);
    }

    /// <summary>
    /// The task behind <c>task.GetAwaiter()</c> or <c>task.ConfigureAwait(...).GetAwaiter()</c>,
    /// with both members the framework's own, or null for any other awaiter.
    /// </summary>
    /// <remarks>
    /// When <c>GetAwaiter()</c> is a <c>ConfiguredTaskAwaitable</c>'s, its receiver is unwrapped
    /// only through <c>ConfigureAwait</c>; anything else is not a task parameter and fails the
    /// caller's check.
    /// </remarks>
    private static ExpressionSyntax? AwaitedTask(ExpressionSyntax awaiter, SemanticModel model, TaskTypes types)
    {
        var task = FrameworkCallReceiver(awaiter, "GetAwaiter", types.IsAwaitable, model);
        return task is null ? null : FrameworkCallReceiver(task, "ConfigureAwait", types.IsTask, model) ?? task;
    }

    // An extension on a base type of Task could stand in for the member and return another task's
    // awaiter, so the method is matched by the type that declares it.
    private static ExpressionSyntax? FrameworkCallReceiver(
        ExpressionSyntax expression, string methodName, Func<ITypeSymbol, bool> isDeclaringType, SemanticModel model) =>
        Unwrap(expression, model) is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } call &&
        string.Equals(member.Name.Identifier.ValueText, methodName, StringComparison.Ordinal) &&
        model.GetSymbolInfo(call).Symbol is IMethodSymbol method &&
        isDeclaringType(method.ContainingType!)
            ? member.Expression
            : null;

    // A cast that calls a user-defined conversion operator yields whatever the operator returns,
    // which may be another task, so unwrapping stops there and the cast binds to the operator, not
    // to the parameter inside it. Identity, reference and unboxing casts keep the same object.
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression, SemanticModel model)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parens: expression = parens.Expression; break;
                case CastExpressionSyntax cast when CallsConversionOperator(cast, model):
                    return expression;
                case CastExpressionSyntax cast: expression = cast.Expression; break;
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = postfix.Operand;
                    break;
                default: return expression;
            }
        }
    }

    // A user-defined conversion followed by another conversion, such as a downcast from the
    // operator's return type to the cast's type, is a chain of conversions that all carry the
    // cast's syntax, with the operator below the top one.
    private static bool CallsConversionOperator(CastExpressionSyntax cast, SemanticModel model)
    {
        for (var operation = model.GetOperation(cast);
             operation is IConversionOperation conversion && conversion.Syntax == cast;
             operation = conversion.Operand)
        {
            if (conversion.OperatorMethod is not null)
                return true;
        }
        return false;
    }

    private static bool IsAntecedent(ExpressionSyntax task, SemanticModel model, TaskTypes types)
    {
        // The type check comes before the search of a helper's references, so a parameter of any
        // other type with a Result or Wait member never starts one. A parameter of a C# 14
        // extension block belongs to the block, not to a method.
        if (model.GetSymbolInfo(Unwrap(task, model)).Symbol is not IParameterSymbol parameter ||
            !types.IsTask(parameter.Type) ||
            parameter.ContainingSymbol is not IMethodSymbol method)
            return false;

        return method.MethodKind switch
        {
            MethodKind.AnonymousFunction => IsContinuationParameter(parameter, model, types),
            MethodKind.Ordinary or MethodKind.LocalFunction => IsHelperFedOnlyAntecedents(parameter, method, model, types),
            _ => false,
        };
    }

    /// <summary>
    /// True when <paramref name="parameter"/>, a parameter of a lambda or anonymous method, is the
    /// antecedent of the continuation that lambda is.
    /// </summary>
    private static bool IsContinuationParameter(IParameterSymbol parameter, SemanticModel model, TaskTypes types)
    {
        // A continuation is handed the antecedent first; its second parameter, if any, is the state.
        if (parameter.Ordinal != 0)
            return false;

        // A lambda parameter the code names is declared in source, inside its lambda.
        var lambda = parameter.DeclaringSyntaxReferences[0].GetSyntax().FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>()!;
        return IsContinuationArgument(model.GetOperation(lambda), types) &&
               !IsWrittenIn(lambda.Body, parameter, model);
    }

    /// <summary>
    /// True when <paramref name="operation"/>, a lambda or a method group, is converted to the
    /// continuation delegate of the framework's <c>ContinueWith</c>. Every overload takes the
    /// continuation first and hands it the antecedent as its first argument.
    /// </summary>
    private static bool IsContinuationArgument(IOperation? operation, TaskTypes types) =>
        operation?.Parent is IDelegateCreationOperation { Parent: IArgumentOperation { Parameter.Ordinal: 0 } argument } &&
        argument.Parameter.ContainingSymbol is IMethodSymbol { Name: "ContinueWith" } continueWith &&
        types.IsTask(continueWith.ContainingType!);

    /// <summary>
    /// True when <paramref name="method"/> is a private method or a local function whose every
    /// reference hands <paramref name="parameter"/>, any of its parameters, a continuation's
    /// antecedent. A private member can only be named inside its containing type, so that type's
    /// declarations, every partial part, bound the search.
    /// </summary>
    private static bool IsHelperFedOnlyAntecedents(IParameterSymbol parameter, IMethodSymbol method, SemanticModel model, TaskTypes types)
    {
        // A private member of a C# 14 extension block can be called from anywhere in the enclosing
        // static class, outside the block the search below covers, and so can a lifted copy of it.
        if (method.IsExtensionMethod ||
            method.ContainingType.IsExtension ||
            (method.MethodKind == MethodKind.Ordinary && method.DeclaredAccessibility != Accessibility.Private))
            return false;

        // The read is in this method's body, so the method is declared in source with a body. A
        // parameter's syntax sits in a parameter list, whose parent is the declaration.
        var declaration = parameter.DeclaringSyntaxReferences[0].GetSyntax().Parent!.Parent!;
        if (IsWrittenIn(BodyOf(declaration), parameter, model))
            return false;

        var references = 0;
        foreach (var typeDeclaration in method.ContainingType.DeclaringSyntaxReferences)
        {
            var root = typeDeclaration.GetSyntax();
            var typeModel = root.SyntaxTree == model.SyntaxTree ? model : model.Compilation.GetSemanticModel(root.SyntaxTree);
            foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (!string.Equals(name.Identifier.ValueText, method.Name, StringComparison.Ordinal) ||
                    typeModel.GetSymbolInfo(name).Symbol is not IMethodSymbol referenced ||
                    !SymbolEqualityComparer.Default.Equals(referenced.OriginalDefinition, method.OriginalDefinition))
                    continue;

                if (!FeedsAntecedent(name, parameter, typeModel, types))
                    return false;
                references++;
            }
        }
        return references > 0;
    }

    /// <summary>
    /// The body of a method or local function that has one: its block, or its arrow expression.
    /// </summary>
    private static SyntaxNode BodyOf(SyntaxNode declaration)
    {
        var (block, arrow) = declaration is LocalFunctionStatementSyntax local
            ? (local.Body, local.ExpressionBody)
            : (((MethodDeclarationSyntax)declaration).Body, ((MethodDeclarationSyntax)declaration).ExpressionBody);
        return (SyntaxNode?)block ?? arrow!.Expression;
    }

    /// <summary>
    /// True when the reference <paramref name="name"/> to a helper hands its
    /// <paramref name="parameter"/> a continuation's antecedent: a method group passed as a
    /// continuation, when the parameter is the first, or a call whose argument for the parameter
    /// is the antecedent.
    /// </summary>
    private static bool FeedsAntecedent(SimpleNameSyntax name, IParameterSymbol parameter, SemanticModel model, TaskTypes types)
    {
        // A name bound to a method is never the left side of a member access, so a member access
        // around it is this.Name or Type.Name.
        var reference = name.Parent as MemberAccessExpressionSyntax ?? (ExpressionSyntax)name;

        // ContinueWith hands a method group the antecedent as its first parameter. Its only other
        // parameter is the object state, and a method group with a Task parameter there does not
        // convert to the continuation (CS1503), so a read of any other parameter is declined.
        if (IsContinuationArgument(model.GetOperation(reference), types))
            return parameter.Ordinal == 0;

        // The call's target is the helper, so its arguments' parameters are the helper's. The
        // argument is found by its parameter, not its position, so named arguments in any order
        // count. An __arglist argument has no parameter. An argument left to its default value has
        // the call, not an argument, as its syntax, and declines.
        return reference.Parent is InvocationExpressionSyntax call &&
               model.GetOperation(call) is IInvocationOperation invocation &&
               invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == parameter.Ordinal)?.Syntax is ArgumentSyntax argument &&
               model.GetSymbolInfo(Unwrap(argument.Expression, model)).Symbol is IParameterSymbol
               {
                   ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction },
               } antecedent &&
               IsContinuationParameter(antecedent, model, types);
    }

    // Data flow covers assignments, ref and out arguments and deconstruction, in nested lambdas too.
    private static bool IsWrittenIn(SyntaxNode body, IParameterSymbol parameter, SemanticModel model) =>
        model.AnalyzeDataFlow(body) is not { Succeeded: true } flow || flow.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default);

    /// <summary>
    /// The framework types a read is matched against, by symbol. They are resolved once per read.
    /// </summary>
    private sealed record TaskTypes(
        INamedTypeSymbol? Task,
        INamedTypeSymbol? TaskOfT,
        INamedTypeSymbol? ConfiguredTaskAwaitable,
        INamedTypeSymbol? ConfiguredTaskAwaitableOfT)
    {
        public static TaskTypes From(Compilation compilation) => new(
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task"),
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredTaskAwaitable"),
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1"));

        public bool IsTask(ITypeSymbol type) => Is(type, Task) || Is(type, TaskOfT);

        public bool IsAwaitable(ITypeSymbol type) =>
            IsTask(type) || Is(type, ConfiguredTaskAwaitable) || Is(type, ConfiguredTaskAwaitableOfT);

        // A type that did not resolve is null and never equals a type the code uses.
        private static bool Is(ITypeSymbol type, INamedTypeSymbol? expected) =>
            SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, expected);
    }
}
