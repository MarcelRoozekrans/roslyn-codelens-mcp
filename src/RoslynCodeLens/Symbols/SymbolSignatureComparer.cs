using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

// Compares ISymbol instances by declared signature rather than object identity.
// Roslyn compiles each project separately, so the same type/method/member appears as a different
// object in the declaring compilation versus any referencing compilation.
// SymbolEqualityComparer.Default treats those as different, causing cross-project lookups
// (references, callers, unused-symbol detection) to miss matches.
// Overloads are told apart by their full signature: parameter types and ref kinds for methods and
// indexers, plus the generic arity of methods and the return type of conversion operators, which C#
// may overload on.
// Assembly version and type-parameter names are ignored, and containing types are compared through the
// solution's NamedTypeSignatureComparer — see there. A type parameter in a signature is compared by its position:
// Run<T>(T) and Run<U>(U) are one signature, which a source declaration and an earlier build of it can spell differently.
// Parameter types and the conversion return type are compared by display string, which leaves out the
// assembly on purpose: a framework type lives in a different assembly per target framework (System.String
// is in mscorlib for net48 and in System.Runtime for net8.0, reached through type forwarding), so comparing
// assemblies would split a method of a net48 or netstandard project from its view in a net8.0 project.
// Roslyn's own Find References ignores assemblies for the same reason
// (SymbolEquivalenceComparer.IgnoreAssembliesInstance).
// The display string also leaves out nullable reference annotations, which C# cannot overload on: the .NET
// reference assemblies declare Console.WriteLine(string? value), net48's mscorlib Console.WriteLine(string value).
// Known limitation: two overloads in the same type whose parameter types share a full name but come from
// different assemblies are treated as one symbol. C# can declare them only through extern aliases, since
// referencing both types otherwise makes the name ambiguous (CS0433).
internal sealed class SymbolSignatureComparer : IEqualityComparer<ISymbol>
{
	// See the header comment.
	private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.CSharpErrorMessageFormat
		.RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

	private readonly NamedTypeSignatureComparer _typeComparer;

	public SymbolSignatureComparer(NamedTypeSignatureComparer typeComparer)
	{
		_typeComparer = typeComparer;
	}

	public bool Equals(ISymbol? x, ISymbol? y)
	{
		if (ReferenceEquals(x, y)) return true;
		if (x is null || y is null) return false;
		if (x.Kind != y.Kind) return false;

		return x switch
		{
			INamedTypeSymbol nt => _typeComparer.Equals(nt, y as INamedTypeSymbol),
			IMethodSymbol m => MethodEquals(m, y as IMethodSymbol),
			_ => MemberEquals(x, y)
		};
	}

	public int GetHashCode(ISymbol obj)
	{
		return obj switch
		{
			INamedTypeSymbol nt => _typeComparer.GetHashCode(nt),
			IMethodSymbol m => MethodHashCode(m),
			_ => MemberHashCode(obj)
		};
	}

	/// <summary>
	/// Whether two members have the same return, property, event or field type. C# does not overload on it, so
	/// <see cref="Equals(ISymbol, ISymbol)"/> leaves it out.
	/// </summary>
	public static bool HaveSameType(ISymbol x, ISymbol y) => (x, y) switch
	{
		(IMethodSymbol a, IMethodSymbol b) => a.RefKind == b.RefKind && TypesEqual(a.ReturnType, b.ReturnType),
		(IPropertySymbol a, IPropertySymbol b) => a.RefKind == b.RefKind && TypesEqual(a.Type, b.Type),
		(IEventSymbol a, IEventSymbol b) => TypesEqual(a.Type, b.Type),
		(IFieldSymbol a, IFieldSymbol b) => a.RefKind == b.RefKind && TypesEqual(a.Type, b.Type),
		_ => true,
	};

	private static bool NamesEqual(ISymbol x, ISymbol y)
		=> string.Equals(NameKey(x), NameKey(y), StringComparison.Ordinal);

	// The metadata name. That of an explicit implementation in C# holds the type arguments of its interface,
	// "Lib.IW<T>.Run", so a type parameter in it is replaced by its position there too. Visual Basic gives an
	// implementation a name of its own, which says nothing about the interface.
	private static string NameKey(ISymbol symbol)
		=> symbol.MetadataName.Contains('.', StringComparison.Ordinal)
			&& ExplicitlyImplemented(symbol) is { } implemented && ContainsTypeParameter(implemented.ContainingType)
				? $"{TypeKey(implemented.ContainingType)}.{implemented.MetadataName}"
				: symbol.MetadataName;

	/// <summary>The interface member that <paramref name="symbol"/> implements explicitly, or null.</summary>
	public static ISymbol? ExplicitlyImplemented(ISymbol symbol) => symbol switch
	{
		IMethodSymbol { ExplicitInterfaceImplementations: [var method, ..] } => method,
		IPropertySymbol { ExplicitInterfaceImplementations: [var property, ..] } => property,
		IEventSymbol { ExplicitInterfaceImplementations: [var @event, ..] } => @event,
		_ => null,
	};

	private static bool TypesEqual(ITypeSymbol x, ITypeSymbol y)
		=> string.Equals(TypeKey(x), TypeKey(y), StringComparison.Ordinal);

	// The display string, with each type parameter replaced by its position. Display strings leave out the assembly on
	// purpose, see the header comment.
	internal static string TypeKey(ITypeSymbol type)
	{
		if (!ContainsTypeParameter(type))
			return type.ToDisplayString(TypeFormat);

		var key = new StringBuilder();
		foreach (var part in type.ToDisplayParts(TypeFormat))
		{
			if (part.Symbol is ITypeParameterSymbol parameter)
				AppendPosition(key, parameter);
			else
				key.Append(part.ToString());
		}
		return key.ToString();
	}

	// As a documentation id has it: ``0 for a method's type parameter, `0 for one of the type, which counts on from the
	// type parameters of the types around it.
	private static void AppendPosition(StringBuilder key, ITypeParameterSymbol parameter)
	{
		var position = parameter.Ordinal;
		for (var outer = parameter.DeclaringType?.ContainingType; outer is not null; outer = outer.ContainingType)
			position += outer.Arity;
		key.Append(parameter.TypeParameterKind == TypeParameterKind.Method ? "``" : "`").Append(position.ToString(CultureInfo.InvariantCulture));
	}

	private static bool ContainsTypeParameter(ITypeSymbol? type) => type switch
	{
		ITypeParameterSymbol => true,
		IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
		IPointerTypeSymbol pointer => ContainsTypeParameter(pointer.PointedAtType),
		IFunctionPointerTypeSymbol function => ContainsTypeParameter(function.Signature.ReturnType)
			|| function.Signature.Parameters.Any(p => ContainsTypeParameter(p.Type)),
		INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter) || ContainsTypeParameter(named.ContainingType),
		_ => false,
	};

	private bool MethodEquals(IMethodSymbol? x, IMethodSymbol? y)
	{
		if (x is null || y is null) return false;
		if (!NamesEqual(x, y)) return false;
		if (x.Arity != y.Arity) return false;
		if (!_typeComparer.Equals(x.ContainingType, y.ContainingType)) return false;
		if (!ParametersEqual(x.Parameters, y.Parameters)) return false;

		return x.MethodKind != MethodKind.Conversion
			|| TypesEqual(x.ReturnType, y.ReturnType);
	}

	private int MethodHashCode(IMethodSymbol m)
	{
		var hc = new HashCode();
		hc.Add(NameKey(m), StringComparer.Ordinal);
		hc.Add(m.Arity);
		hc.Add(_typeComparer.GetHashCode(m.ContainingType));
		AddParameters(ref hc, m.Parameters);
		if (m.MethodKind == MethodKind.Conversion)
			hc.Add(TypeKey(m.ReturnType), StringComparer.Ordinal);
		return hc.ToHashCode();
	}

	// Indexers are the only overloadable members besides methods; for every other member the
	// parameter lists are empty.
	private bool MemberEquals(ISymbol x, ISymbol y)
	{
		if (!NamesEqual(x, y)) return false;
		if (!ContainerEquals(x, y)) return false;
		return ParametersEqual(IndexerParameters(x), IndexerParameters(y));
	}

	private int MemberHashCode(ISymbol s)
	{
		var hc = new HashCode();
		hc.Add(NameKey(s), StringComparer.Ordinal);
		hc.Add(ContainerHashCode(s));
		AddParameters(ref hc, IndexerParameters(s));
		return hc.ToHashCode();
	}

	private bool ContainerEquals(ISymbol x, ISymbol y)
	{
		if (x.ContainingType is not null || y.ContainingType is not null)
			return _typeComparer.Equals(x.ContainingType, y.ContainingType);
		return string.Equals(NamespaceKey(x), NamespaceKey(y), StringComparison.Ordinal);
	}

	private int ContainerHashCode(ISymbol symbol)
	{
		return symbol.ContainingType is { } containingType
			? _typeComparer.GetHashCode(containingType)
			: StringComparer.Ordinal.GetHashCode(NamespaceKey(symbol));
	}

	private static string NamespaceKey(ISymbol symbol)
	{
		return symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;
	}

	private static ImmutableArray<IParameterSymbol> IndexerParameters(ISymbol symbol)
	{
		return symbol is IPropertySymbol property ? property.Parameters : [];
	}

	private static bool ParametersEqual(ImmutableArray<IParameterSymbol> x, ImmutableArray<IParameterSymbol> y)
	{
		if (x.Length != y.Length) return false;

		for (int i = 0; i < x.Length; i++)
		{
			if (x[i].RefKind != y[i].RefKind)
				return false;
			if (!TypesEqual(x[i].Type, y[i].Type))
				return false;
		}

		return true;
	}

	private static void AddParameters(ref HashCode hc, ImmutableArray<IParameterSymbol> parameters)
	{
		hc.Add(parameters.Length);
		foreach (var p in parameters)
		{
			hc.Add(p.RefKind);
			hc.Add(TypeKey(p.Type), StringComparer.Ordinal);
		}
	}
}
