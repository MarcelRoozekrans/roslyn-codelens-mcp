using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class GetOverloadsLogic
{
    private static readonly SymbolDisplayFormat SignatureFormat =
        SymbolDisplayFormat.CSharpShortErrorMessageFormat;

    public static GetOverloadsResult Execute(
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string symbol)
    {
        var (containingType, methodName) = ResolveContainingTypeAndName(resolver, metadata, symbol);
        if (containingType is null || string.IsNullOrEmpty(methodName))
            return new GetOverloadsResult(string.Empty, []);

        // A target framework can declare overloads the others lack.
        var overloads = resolver.GetMembersOfAllInstances(containingType, methodName)
            .OfType<IMethodSymbol>()
            .Where(m => m.MethodKind != MethodKind.UserDefinedOperator
                     && m.MethodKind != MethodKind.Conversion)
            .Select(BuildOverloadInfo)
            .ToList();

        overloads.Sort((a, b) =>
        {
            var byCount = a.Parameters.Count.CompareTo(b.Parameters.Count);
            if (byCount != 0) return byCount;
            return string.CompareOrdinal(a.Signature, b.Signature);
        });

        return new GetOverloadsResult(
            ContainingType: containingType.ToDisplayString(),
            Overloads: overloads);
    }

    private static (INamedTypeSymbol? Type, string Name) ResolveContainingTypeAndName(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string symbol)
    {
        symbol = NameSpelling.Normalize(symbol);
        var lastDot = symbol.LastIndexOf('.');
        if (lastDot < 0) return (null, string.Empty);

        // Constructor case: Type.Type or Type..ctor → resolve as ".ctor" on Type.
        // Known ambiguities (rare in practice; not handled here):
        //   - Nested type sharing the outer's name (`Foo.Foo` could mean nested-type lookup).
        //   - Namespace named like a type (`MyApp.MyApp`) — interpreted as ctor; falls through
        //     to empty result if no such ctor exists.
        // Ordinary self-named static methods aren't reachable via this heuristic; they'd
        // need to be queried with the containing type's parent qualifier.
        var constructorType = SymbolResolver.GetConstructorTypeName(symbol);
        var isConstructor = constructorType != null;
        var methodName = isConstructor ? ".ctor" : symbol[(lastDot + 1)..];

        // 1) Source path: SymbolResolver.FindMethods works for ordinary methods. For
        //    constructors, walk types directly because FindMethods uses the literal
        //    segment as the member name.
        if (constructorType == null)
        {
            var methods = resolver.FindMethods(symbol);
            // The method can be that of any target framework; the indexed type leads to all of them.
            if (methods.Count > 0)
                return (resolver.GetIndexed(methods[0].ContainingType), methodName);
        }
        else
        {
            foreach (var type in resolver.FindConstructorTypes(constructorType, asDeclared: true))
                if (resolver.FindInstanceConstructors(type).Count > 0)
                    return (type, methodName);
        }

        // 2) Metadata fallback.
        var resolved = metadata.Resolve(symbol);
        if (resolved?.Symbol is IMethodSymbol mm)
            return (mm.ContainingType, methodName);
        if (resolved?.Symbol is INamedTypeSymbol nt && isConstructor)
            return (nt, methodName);

        return (null, string.Empty);
    }

    private static OverloadInfo BuildOverloadInfo(IMethodSymbol method)
    {
        var location = method.Locations.FirstOrDefault(l => l.IsInSource);
        var (file, line) = (string.Empty, 0);
        if (location is not null)
        {
            var span = location.GetLineSpan();
            (file, line) = (span.Path, span.StartLinePosition.Line + 1);
        }

        return new OverloadInfo(
            Signature: method.ToDisplayString(SignatureFormat),
            ReturnType: method.ReturnType.ToDisplayString(),
            Parameters: method.Parameters.Select(MethodDisplayHelpers.BuildParameter).ToList(),
            Accessibility: MethodDisplayHelpers.AccessibilityToString(method.DeclaredAccessibility),
            IsStatic: method.IsStatic,
            IsVirtual: method.IsVirtual,
            IsAbstract: method.IsAbstract,
            IsOverride: method.IsOverride,
            IsAsync: method.IsAsync,
            IsExtensionMethod: method.IsExtensionMethod,
            TypeParameters: method.TypeParameters.Select(t => t.Name).ToList(),
            XmlDocSummary: MethodDisplayHelpers.ExtractSummary(method),
            FilePath: file,
            Line: line);
    }
}
