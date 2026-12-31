using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

// Compares INamedTypeSymbol by signature (namespace, containing types, name, arity, canonical assembly)
// rather than object identity. Roslyn creates a separate symbol object for each Compilation, so the same
// type appears as a different object in the declaring project versus any referencing project.
// SymbolEqualityComparer.Default treats those as different, breaking cross-project index lookups.
// The containing-type chain keeps nested types apart from top-level types and from nested types of
// the same name in other outer types.
// The assembly is compared through the solution's TypeForwardingMap: the instances of a forwarded framework
// type (System.IDisposable in mscorlib, netstandard and System.Runtime) are one type, while two projects that
// each declare the same full name stay two types. The map is built per loaded solution, so the comparer is
// owned by its SymbolResolver.
// Two file-local types of one name are two types when their files differ, see FileLocalTypeMap, which also says which
// ones of two target frameworks are one type.
// Intentional omissions: type-parameter names (may differ between source and metadata) and
// assembly version (to tolerate multi-targeting and binding redirects).
// The extension blocks of a class have no name, so the receiver tells them apart, compared as SymbolSignatureComparer
// compares a parameter. Not their metadata name: it also changes with the receiver's name, attributes and nullability,
// in which the target frameworks of one project can differ.
// Null-safe on ContainingNamespace and ContainingAssembly to tolerate ErrorTypeSymbol
// instances (e.g. NoPiaMissingCanonicalTypeSymbol) that surface from AllInterfaces / BaseType
// when references are unresolved.
internal sealed class NamedTypeSignatureComparer : IEqualityComparer<INamedTypeSymbol>
{
	private readonly TypeForwardingMap _forwarding;
	private readonly FileLocalTypeMap _fileLocalTypes;

	public NamedTypeSignatureComparer(TypeForwardingMap forwarding, FileLocalTypeMap fileLocalTypes)
	{
		_forwarding = forwarding;
		_fileLocalTypes = fileLocalTypes;
	}

	public bool Equals(INamedTypeSymbol? x, INamedTypeSymbol? y)
	{
		if (ReferenceEquals(x, y)) return true;
		if (x is null || y is null) return false;
		if (x.Arity != y.Arity
			|| !string.Equals(x.Name, y.Name, StringComparison.Ordinal)
			|| !string.Equals(ReceiverKey(x), ReceiverKey(y), StringComparison.Ordinal)
			|| !NamespacesEqual(x.ContainingNamespace, y.ContainingNamespace))
		{
			return false;
		}

		// A nested type lives in the assembly and the file of its outermost type, so only the top level compares those.
		if (x.ContainingType is not null || y.ContainingType is not null)
			return Equals(x.ContainingType, y.ContainingType);
		return string.Equals(_forwarding.GetCanonicalAssemblyName(x), _forwarding.GetCanonicalAssemblyName(y), StringComparison.Ordinal)
			&& string.Equals(_fileLocalTypes.FileKey(x), _fileLocalTypes.FileKey(y), StringComparison.Ordinal);
	}

	public int GetHashCode(INamedTypeSymbol obj)
	{
		// A source generator can declare a file-local type of one name in each of its files, so the file is hashed too. Not
		// for a generic type: finding out whether it is file-local takes a new string, and more types are hashed than compared.
		return HashCode.Combine(
			obj.Name,
			obj is { ContainingType: null, Arity: 0 } ? _fileLocalTypes.FileKey(obj) : null,
			ReceiverKey(obj),
			obj.Arity,
			NamespaceHashCode(obj.ContainingNamespace),
			obj.ContainingType is { } containingType
				? GetHashCode(containingType)
				: StringComparer.Ordinal.GetHashCode(_forwarding.GetCanonicalAssemblyName(obj) ?? string.Empty));
	}

	// Null for any type but an extension block, and for a block whose receiver does not parse.
	private static string? ReceiverKey(INamedTypeSymbol type) =>
		type is { IsExtension: true, ExtensionParameter: { } receiver }
			? $"{receiver.RefKind} {SymbolSignatureComparer.TypeKey(receiver.Type)}"
			: null;

	// Name by name rather than through ToDisplayString(): the index hashes every type of every compilation.
	private static bool NamespacesEqual(INamespaceSymbol? x, INamespaceSymbol? y)
	{
		while (x is not null && y is not null)
		{
			if (x.IsGlobalNamespace || y.IsGlobalNamespace)
				return x.IsGlobalNamespace && y.IsGlobalNamespace;
			if (!string.Equals(x.Name, y.Name, StringComparison.Ordinal))
				return false;

			x = x.ContainingNamespace;
			y = y.ContainingNamespace;
		}
		return x is null && y is null;
	}

	private static int NamespaceHashCode(INamespaceSymbol? ns)
	{
		var hash = new HashCode();
		for (; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
			hash.Add(ns.Name, StringComparer.Ordinal);
		return hash.ToHashCode();
	}
}