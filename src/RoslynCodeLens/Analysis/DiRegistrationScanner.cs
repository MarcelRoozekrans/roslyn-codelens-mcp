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
        "AddHttpClient", "AddTypedClient", "AddHostedService", "AddDbContext",
        "AddDbContextPool", "AddDbContextFactory", "AddPooledDbContextFactory"
    };

    private const string DiNamespace = "Microsoft.Extensions.DependencyInjection";
    private const string HostedServiceInterface = "Microsoft.Extensions.Hosting.IHostedService";
    private const string DbContextFactoryInterface = "Microsoft.EntityFrameworkCore.IDbContextFactory";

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
        // By id, because two projects in different folders can share a name.
        foreach (var scanTree in SolutionScanner.EnumerateTrees(
                     loaded, resolver,
                     scopeDiscriminator: static (projectId, _, _) => projectId.Id.ToString("N"),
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

                foreach (var (serviceName, implementationName, lifetime)
                         in DescribeRows(methodName, methodSymbol, invocation, semanticModel, cancellationToken))
                {
                    if (!MatchesSymbol(serviceName, symbol) && !MatchesSymbol(implementationName, symbol))
                        continue;

                    var lineSpan = scanTree.Tree.GetLineSpan(invocation.Span, cancellationToken);
                    results.Add(new DiRegistration(
                        serviceName,
                        implementationName,
                        lifetime,
                        lineSpan.Path,
                        lineSpan.StartLinePosition.Line + 1));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Every (service, implementation, lifetime) row one registration call adds: one for a lifetime
    /// method, any number for a framework helper (<c>AddDbContextFactory</c> registers two), and none
    /// for a call the scanner can't read or a same-named method outside the DI namespace.
    /// </summary>
    private static IReadOnlyList<(string Service, string Implementation, string Lifetime)> DescribeRows(
        string methodName,
        IMethodSymbol methodSymbol,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        if (FrameworkMethodNames.Contains(methodName))
        {
            return IsFrameworkDiMethod(methodSymbol)
                ? DescribeFramework(methodName, methodSymbol, invocation, semanticModel, cancellationToken)
                : [];
        }

        return Describe(invocation, methodSymbol, semanticModel, cancellationToken)
            is ({ } service, { } implementation)
            ? [(service, implementation, ExtractLifetime(methodName))]
            : [];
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
    /// The rows a typed framework helper registers, each with its lifetime; empty when the call
    /// names no type. The non-generic <c>AddHttpClient("name")</c> is such a call: it adds named
    /// configuration and the <c>HttpClient</c> plumbing every <c>AddHttpClient</c> overload adds,
    /// but registers no type of the caller's.
    /// <para>
    /// The EF Core rules were read off the service descriptors EF Core 9 actually adds.
    /// <c>AddDbContextFactory</c> registers the factory at its <c>lifetime</c> AND the context
    /// itself, Scoped when the factory is a Singleton (a singleton context would be shared across
    /// requests) and otherwise at the factory's lifetime. <c>AddPooledDbContextFactory</c>
    /// registers the factory, and from EF Core 10 also the context as Scoped; the version is read
    /// from the assembly the call binds to.
    /// </para>
    /// </summary>
    private static IReadOnlyList<(string Service, string Implementation, string Lifetime)> DescribeFramework(
        string methodName,
        IMethodSymbol method,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var typeArgs = method.TypeArguments;
        if (typeArgs.Length == 0) return [];

        var first = typeArgs[0].ToDisplayString();
        var second = typeArgs.Length >= 2 ? typeArgs[1].ToDisplayString() : first;

        switch (methodName)
        {
            case "AddHostedService":
                return [(HostedServiceInterface, first, "Singleton")];

            // AddTypedClient is chained onto an AddHttpClient builder, typically a named one, and
            // registers its client the same way the typed AddHttpClient overloads do.
            case "AddHttpClient":
            case "AddTypedClient":
                // The factory overloads, `AddTypedClient<IApiClient>(http => new ApiClient())`,
                // name the implementation only in the factory, as AddSingleton's do.
                return [(first, typeArgs.Length == 1 && HasClientFactory(method)
                    ? ResolveFactoryImplementation(invocation, semanticModel, cancellationToken) ?? UnresolvedFactory
                    : second, "Transient")];

            case "AddDbContextPool":
                return WithOwnImplementationRow((first, second, "Scoped"));

            case "AddPooledDbContextFactory":
            {
                var factory = DbContextFactoryOf(first);
                return method.ContainingAssembly.Identity.Version.Major >= 10
                    ? [(factory, factory, "Singleton"), (first, first, "Scoped")]
                    : [(factory, factory, "Singleton")];
            }

            case "AddDbContextFactory":
            {
                var factory = DbContextFactoryOf(first);
                var lifetime = ReadLifetimeArgument(invocation, semanticModel, "lifetime", "Singleton", cancellationToken);
                var contextLifetime = string.Equals(lifetime, "Singleton", StringComparison.Ordinal) ? "Scoped" : lifetime;
                return
                [
                    (factory, typeArgs.Length >= 2 ? second : factory, lifetime),
                    (first, first, contextLifetime),
                ];
            }

            default: // AddDbContext
                return WithOwnImplementationRow(
                    (first, second, ReadLifetimeArgument(invocation, semanticModel, "contextLifetime", "Scoped", cancellationToken)));
        }
    }

    /// <summary>
    /// The two-type <c>AddDbContext</c> and <c>AddDbContextPool</c> also register the
    /// implementation under its own type, at the same lifetime, so it can be injected directly.
    /// </summary>
    private static IReadOnlyList<(string Service, string Implementation, string Lifetime)> WithOwnImplementationRow(
        (string Service, string Implementation, string Lifetime) row) =>
        string.Equals(row.Service, row.Implementation, StringComparison.Ordinal)
            ? [row]
            : [row, (row.Implementation, row.Implementation, row.Lifetime)];

    // Whether the call takes a factory that returns its client: a Func whose last type argument
    // is the method's type argument.
    private static bool HasClientFactory(IMethodSymbol method)
        => method.Parameters.Any(p => p.Type is INamedTypeSymbol { Name: "Func", TypeArguments: [.., var result] }
                                      && SymbolEqualityComparer.Default.Equals(result, method.TypeArguments[0]));

    private static string DbContextFactoryOf(string context) => $"{DbContextFactoryInterface}<{context}>";

    /// <summary>
    /// The <c>ServiceLifetime</c> member passed for
    /// <paramref name="parameterName"/>, read through the bound operation so a named or positional
    /// argument both resolve and another <c>ServiceLifetime</c> parameter (AddDbContext's
    /// <c>optionsLifetime</c>) is never mistaken for it. An omitted argument arrives as an implicit
    /// one carrying the parameter default. A variable or call has no constant, which gives
    /// <c>(unresolved)</c> rather than the default reported as if the code asked for it.
    /// <paramref name="fallback"/> covers a call whose operation or parameter can't be read.
    /// </summary>
    private static string ReadLifetimeArgument(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        string parameterName,
        string fallback,
        CancellationToken cancellationToken)
    {
        if (semanticModel.GetOperation(invocation, cancellationToken) is not IInvocationOperation op)
            return fallback;

        var arg = op.Arguments.FirstOrDefault(a => string.Equals(a.Parameter?.Name, parameterName, StringComparison.Ordinal));
        if (arg is null) return fallback;

        if (arg.Value.ConstantValue is { HasValue: true } constant
            && arg.Value.Type is { } enumType)
        {
            var member = enumType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, constant.Value));
            if (member is not null) return member.Name;
        }

        return UnresolvedLifetime;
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
        // An exact name always matches, so `IRepo<int>` finds a generic declared in the global
        // namespace, whose full name has no dot outside its type arguments.
        if (string.Equals(fullName, symbol, StringComparison.Ordinal))
            return true;
        if (symbol.Contains('.', StringComparison.Ordinal))
            return false;

        // A simple name is compared against the type's own name: the segment after the last dot
        // that sits OUTSIDE any type-argument list or tuple, cut at its own `<`. A plain last-dot
        // split lands inside the arguments of `Demo.IRepo<Demo.Item>`; cutting at the first `<`
        // instead takes `Outer` from `Demo.Outer<int>.Inner`. A name with no such dot — a tuple,
        // or an anonymous type's `<anonymous type: …>` — starts at 0, and since its first `<` or
        // `(` is not an identifier character it can never equal a simple name.
        var (nameStart, nameEnd) = SimpleNameSpan(fullName);
        return nameEnd - nameStart == symbol.Length
               && string.Compare(fullName, nameStart, symbol, 0, symbol.Length, StringComparison.Ordinal) == 0;
    }

    private static (int Start, int End) SimpleNameSpan(string fullName)
    {
        var depth = 0;
        var lastTopLevelDot = -1;
        for (var i = 0; i < fullName.Length; i++)
        {
            switch (fullName[i])
            {
                case '<' or '(' or '[': depth++; break;
                case '>' or ')' or ']': depth--; break;
                case '.' when depth == 0: lastTopLevelDot = i; break;
            }
        }

        var start = lastTopLevelDot + 1;
        var end = start;
        while (end < fullName.Length && fullName[end] is not ('<' or '('))
            end++;

        // The type arguments must close the name: `Demo.IRepo<Demo.Item>[]` is an array, not an
        // IRepo, so anything after the closing `>` (an array rank, a `?`) gives an empty span.
        if (end < fullName.Length && fullName[end] == '<' && ClosingAngle(fullName, end) != fullName.Length - 1)
            return (start, start);
        return (start, end);
    }

    private static int ClosingAngle(string fullName, int open)
    {
        var depth = 0;
        for (var i = open; i < fullName.Length; i++)
        {
            if (fullName[i] == '<') depth++;
            else if (fullName[i] == '>' && --depth == 0) return i;
        }

        return -1;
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
