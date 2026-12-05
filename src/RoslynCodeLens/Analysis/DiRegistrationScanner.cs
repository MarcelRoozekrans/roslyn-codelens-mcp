using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The solution-wide scan for <c>IServiceCollection</c> registrations of a type, shared by
/// <c>get_di_registrations</c> and <c>get_instantiation_options</c>.
/// <para>
/// Generated trees ARE scanned, via the scanner's <c>includeGenerated</c> opt-in. Most scanners
/// skip them because they report things a human should go and fix; this one reports what the
/// program actually does at startup. A registration emitted by a source generator wires up the
/// container exactly as a hand-written one does, so omitting it would not make the answer quieter
/// — it would make it wrong. The pre-migration hand-rolled loop saw them too; this preserves that.
/// </para>
/// </summary>
public static class DiRegistrationScanner
{
    private static readonly HashSet<string> DiMethodNames = new(StringComparer.Ordinal)
    {
        "AddTransient", "AddScoped", "AddSingleton",
        "TryAddTransient", "TryAddScoped", "TryAddSingleton",
        "AddKeyedTransient", "AddKeyedScoped", "AddKeyedSingleton"
    };

    private static bool IsRegistrationName(string name) =>
        DiMethodNames.Contains(name) || FrameworkMethodNames.Contains(name);

    /// <summary>
    /// Framework helpers that register a service without a lifetime-named method. Unlike the
    /// lifetime methods these are matched by the bound method's namespace as well, so a user method
    /// that happens to share a name registers nothing.
    /// </summary>
    private static readonly HashSet<string> FrameworkMethodNames = new(StringComparer.Ordinal)
    {
        "AddHttpClient", "AddHostedService", "AddDbContext"
    };

    private const string DiNamespace = "Microsoft.Extensions.DependencyInjection";
    private const string HostedServiceInterface = "Microsoft.Extensions.Hosting.IHostedService";

    /// <summary>
    /// Recorded when a factory lambda's body is not a plain <c>new</c>: the service IS registered,
    /// so dropping the row would be wrong, but naming an implementation would be a guess.
    /// </summary>
    private const string UnresolvedFactory = "(factory)";

    /// <summary>Recorded when an explicit lifetime argument is not a compile-time constant.</summary>
    private const string UnresolvedLifetime = "(unresolved)";

    public static IReadOnlyList<DiRegistration> Scan(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string symbol,
        CancellationToken cancellationToken = default)
    {
        var results = new List<DiRegistration>();

        // Scoped by PROJECT, not by tree alone. A registration is a per-project fact: two projects
        // linking one file each genuinely register the service, and the scanner's dedupe is
        // first-one-wins, so tree-identity alone would award the file to whichever project sorts
        // first and delete the other's registrations outright. Measured, not reasoned: with the
        // discriminator dropped, Two_projects_sharing_a_file_path... reports 1 instead of 2.
        foreach (var scanTree in SolutionScanner.EnumerateTrees(
                     loaded, resolver,
                     scopeDiscriminator: static (projectName, _) => projectName,
                     includeGenerated: true,
                     cancellationToken: cancellationToken))
        {
            // Syntactic pre-filter: binding is the expensive half of the scan, and a file with no
            // Add*/TryAdd* call by name can hold no registration whatever it binds to.
            var invocations = scanTree.Root.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(i => GetMethodName(i) is { } name && IsRegistrationName(name))
                .ToList();
            if (invocations.Count == 0) continue;

            var semanticModel = scanTree.SemanticModel();
            foreach (var invocation in invocations)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var methodName = GetMethodName(invocation)!;
                if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol
                    is not IMethodSymbol methodSymbol)
                    continue;

                var isFramework = FrameworkMethodNames.Contains(methodName);
                if (isFramework && !IsFrameworkDiMethod(methodSymbol))
                    continue;

                if ((isFramework
                        ? DescribeFramework(methodName, methodSymbol)
                        : Describe(invocation, methodSymbol, semanticModel, cancellationToken))
                    is not ({ } serviceName, { } implementationName))
                    continue;

                if (!MatchesSymbol(serviceName, symbol) && !MatchesSymbol(implementationName, symbol))
                    continue;

                var lineSpan = scanTree.Tree.GetLineSpan(invocation.Span, cancellationToken);
                results.Add(new DiRegistration(
                    serviceName,
                    implementationName,
                    isFramework
                        ? FrameworkLifetime(methodName, invocation, semanticModel, cancellationToken)
                        : ExtractLifetime(methodName),
                    lineSpan.Path,
                    lineSpan.StartLinePosition.Line + 1));
            }
        }

        return results;
    }

    /// <summary>
    /// The (service, implementation) pair a registration call expresses, or null when the call is
    /// not one this scanner can read.
    /// </summary>
    private static (string Service, string Implementation)? Describe(
        InvocationExpressionSyntax invocation,
        IMethodSymbol methodSymbol,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var typeArgs = methodSymbol.TypeArguments;

        if (typeArgs.Length >= 2)
            return (typeArgs[0].ToDisplayString(), typeArgs[1].ToDisplayString());

        if (typeArgs.Length == 1)
        {
            var service = typeArgs[0].ToDisplayString();
            // `AddSingleton<IFoo>(sp => new Foo())` names its implementation nowhere in the type
            // arguments — only in the lambda body. Without this the row would claim IFoo registers
            // itself, which is both wrong and the opposite of useful for a "who implements this".
            var fromFactory = ResolveFactoryImplementation(invocation, semanticModel, cancellationToken);
            return (service, fromFactory ?? service);
        }

        return DescribeTypeOfPair(invocation, semanticModel, cancellationToken);
    }

    private static bool IsFrameworkDiMethod(IMethodSymbol method) =>
        string.Equals(method.ContainingNamespace?.ToDisplayString(), DiNamespace, StringComparison.Ordinal);

    /// <summary>
    /// The pair for the typed framework helpers. The non-generic <c>AddHttpClient("name")</c> names
    /// no type, so it yields null and is not a registration of one.
    /// </summary>
    private static (string Service, string Implementation)? DescribeFramework(
        string methodName, IMethodSymbol method)
    {
        var typeArgs = method.TypeArguments;
        if (typeArgs.Length == 0) return null;

        if (string.Equals(methodName, "AddHostedService", StringComparison.Ordinal))
            return (HostedServiceInterface, typeArgs[0].ToDisplayString());

        return typeArgs.Length >= 2
            ? (typeArgs[0].ToDisplayString(), typeArgs[1].ToDisplayString())
            : (typeArgs[0].ToDisplayString(), typeArgs[0].ToDisplayString());
    }

    private static string FrameworkLifetime(
        string methodName,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        switch (methodName)
        {
            case "AddHttpClient": return "Transient";
            case "AddHostedService": return "Singleton";
        }

        // AddDbContext: the contextLifetime parameter, which defaults to Scoped. Bound through the
        // operation so a named or positional argument both resolve, and optionsLifetime — the other
        // ServiceLifetime parameter — is never mistaken for it.
        if (semanticModel.GetOperation(invocation, cancellationToken) is IInvocationOperation op)
        {
            var arg = op.Arguments.FirstOrDefault(a => string.Equals(a.Parameter?.Name, "contextLifetime", StringComparison.Ordinal));
            if (arg is not null)
            {
                // An omitted argument arrives as an implicit one carrying the parameter default, so
                // it resolves to Scoped here. A variable or call has no constant: say so rather than
                // report the default as if it were what the code asked for.
                if (arg.Value.ConstantValue is { HasValue: true } constant
                    && arg.Value.Type is { } enumType)
                {
                    var member = enumType.GetMembers().OfType<IFieldSymbol>()
                        .FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, constant.Value));
                    if (member is not null) return member.Name;
                }

                return UnresolvedLifetime;
            }
        }

        return "Scoped";
    }

    /// <summary>
    /// The non-generic <c>Add*(typeof(IFoo), typeof(Foo))</c> overloads. Only <c>typeof</c>
    /// arguments are considered, in source order, so the keyed overloads — whose key sits BETWEEN
    /// the two types — read correctly without a separate case.
    /// </summary>
    private static (string Service, string Implementation)? DescribeTypeOfPair(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var typeOfs = invocation.ArgumentList.Arguments
            .Select(a => a.Expression)
            .OfType<TypeOfExpressionSyntax>()
            .ToList();
        if (typeOfs.Count is not (1 or 2)) return null;

        var service = semanticModel.GetTypeInfo(typeOfs[0].Type, cancellationToken).Type;
        if (service is null) return null;

        if (typeOfs.Count == 1)
        {
            var single = service.ToDisplayString();
            return (single, single);
        }

        var implementation = semanticModel.GetTypeInfo(typeOfs[1].Type, cancellationToken).Type;
        return implementation is null
            ? null
            : (service.ToDisplayString(), implementation.ToDisplayString());
    }

    /// <summary>
    /// The implementation a factory argument constructs, or null when the call has no factory
    /// argument at all (a plain <c>AddScoped&lt;Foo&gt;()</c>, which registers itself).
    /// </summary>
    private static string? ResolveFactoryImplementation(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var lambda = invocation.ArgumentList.Arguments
            .Select(a => a.Expression)
            .OfType<AnonymousFunctionExpressionSyntax>()
            .FirstOrDefault();
        if (lambda is null) return null;

        // A statement-bodied lambda, a method call, a conditional — anything but a `new` — is left
        // unresolved rather than guessed at.
        if (lambda.ExpressionBody is not BaseObjectCreationExpressionSyntax creation)
            return UnresolvedFactory;

        return semanticModel.GetTypeInfo(creation, cancellationToken).Type?.ToDisplayString()
               ?? UnresolvedFactory;
    }

    private static string? GetMethodName(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            IdentifierNameSyntax identifier => identifier.Identifier.Text,
            _ => null
        };
    }

    private static bool MatchesSymbol(string fullName, string symbol)
    {
        if (symbol.Contains('.', StringComparison.Ordinal))
            return string.Equals(fullName, symbol, StringComparison.Ordinal);

        // A simple name is compared against the type's own name, generic arguments removed first:
        // the last dot of `Demo.IRepo<Demo.Item>` sits inside the argument list, so splitting
        // before stripping would compare against `Item>`.
        var genericStart = fullName.IndexOf('<', StringComparison.Ordinal);
        var nameEnd = genericStart >= 0 ? genericStart : fullName.Length;
        var nameStart = fullName.LastIndexOf('.', nameEnd - 1) + 1;
        return nameEnd - nameStart == symbol.Length
               && string.Compare(fullName, nameStart, symbol, 0, symbol.Length, StringComparison.Ordinal) == 0;
    }

    private static string ExtractLifetime(string methodName)
    {
        var name = methodName;
        if (name.StartsWith("TryAdd", StringComparison.Ordinal))
            name = name.Substring(6);
        else if (name.StartsWith("Add", StringComparison.Ordinal))
            name = name.Substring(3);

        if (name.StartsWith("Keyed", StringComparison.Ordinal))
            name = name.Substring(5);

        return name;
    }
}
