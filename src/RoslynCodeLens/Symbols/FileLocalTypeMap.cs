using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

// Tells the `file` types of one name apart, and matches those that the target frameworks of a project each declare.
// The metadata name of a file-local type holds its file, "<Name>F" + a hash of the path + "__Type". A file that two
// target frameworks compile gives both the same metadata name. A generated file does not, because its path has the
// framework in it (obj/Debug/net10.0/...). Such types are one type when their file name is the same and each compilation
// has only one that is left after the shared files are taken out. When that leaves a choice, all of them stay types of
// their own, because a tool that lists a type twice hides nothing.
// The builds of a referenced assembly are matched in the same way, since a package has one per target framework too, and
// so is a compiled copy of a project, which can be built from another path.
// The metadata name is read rather than INamedTypeSymbol.IsFileLocal, which is false for a compiled type.
internal sealed class FileLocalTypeMap
{
	public static readonly FileLocalTypeMap Empty = new([]);

	// Every set of metadata names that stand for one type, under each of those names. Names without another are left out.
	private readonly Dictionary<TypeKey, string[]> _sameType;

	private FileLocalTypeMap(Dictionary<TypeKey, string[]> sameType) => _sameType = sameType;

	public static FileLocalTypeMap Build(IReadOnlyCollection<Compilation> compilations)
	{
		var sameType = new Dictionary<TypeKey, string[]>();
		foreach (var builds in Builds(compilations).GroupBy(a => a.Identity.Name, StringComparer.Ordinal).Where(g => g.Skip(1).Any()))
		{
			// Per type and file name: the metadata names, each with the assemblies that have it.
			var declared = new Dictionary<TypeKey, Dictionary<string, HashSet<IAssemblySymbol>>>();
			foreach (var assembly in builds)
				AddFileLocalTypes(assembly.GlobalNamespace, assembly, declared);

			foreach (var (key, byMetadataName) in declared)
			{
				var metadataNames = NamesOfOneType(byMetadataName);
				foreach (var metadataName in metadataNames)
					sameType[key with { MetadataName = metadataName }] = metadataNames;
			}
		}

		return new FileLocalTypeMap(sameType);
	}

	// The assembly of each compilation, and once each referenced file that has file-local types. The compilations have a
	// symbol each for a file when they bind its references differently. A project seen through another compilation is left
	// out, because its types have the same names there.
	private static IEnumerable<IAssemblySymbol> Builds(IReadOnlyCollection<Compilation> compilations)
	{
		var seen = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
		var files = new HashSet<(string Name, Guid Build)>();
		return compilations.Select(c => c.Assembly).Concat(compilations
			.SelectMany(c => c.SourceModule.ReferencedAssemblySymbols)
			.Where(a => seen.Add(a) && a.GetMetadata() is { } metadata
				&& files.Add((a.Identity.Name, metadata.GetModules()[0].GetModuleVersionId()))
				&& metadata.GetModules().Any(m => HasFileLocalTypes(m.GetMetadataReader()))));
	}

	// Few assemblies have any, and this is read again on every edit. The names in the metadata say so without a symbol, or
	// a string, for each type.
	private static bool HasFileLocalTypes(MetadataReader reader)
	{
		foreach (var handle in reader.TypeDefinitions)
		{
			var name = reader.GetTypeDefinition(handle).Name;
			if (reader.StringComparer.StartsWith(name, "<") && reader.GetString(name).Contains(">F", StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// What stands for the file of a top-level file-local type: equal for the types of one name that are one type, and null
	/// for any other type.
	/// </summary>
	public string? FileKey(INamedTypeSymbol type)
	{
		var own = type.MetadataName;
		if (!IsFileLocal(type, own))
			return null;
		return NamesOf(type, own) is [var first, ..] ? first : own;
	}

	/// <summary>
	/// The metadata names that other compilations of its project can have a top-level type under, besides its own. At most one
	/// of all these names exists in each compilation.
	/// </summary>
	public IReadOnlyList<string> OtherMetadataNames(INamedTypeSymbol type)
	{
		var own = type.MetadataName;
		return IsFileLocal(type, own) ? [.. NamesOf(type, own).Where(n => !string.Equals(n, own, StringComparison.Ordinal))] : [];
	}

	private string[] NamesOf(INamedTypeSymbol type, string metadataName)
		=> _sameType.Count > 0 && type.ContainingAssembly is { } assembly
			&& _sameType.TryGetValue(new TypeKey(assembly.Identity.Name, NamespaceName(type), metadataName), out var names)
				? names
				: [];

	// The names that are not in every assembly, if there are several and no assembly has two of them.
	private static string[] NamesOfOneType(Dictionary<string, HashSet<IAssemblySymbol>> byMetadataName)
	{
		if (byMetadataName.Count < 2)
			return [];

		var all = byMetadataName.Values.SelectMany(a => a).ToHashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
		var left = byMetadataName.Where(n => n.Value.Count < all.Count).ToList();
		var seen = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
		return left.Count > 1 && left.TrueForAll(n => n.Value.All(seen.Add)) ? left.ConvertAll(n => n.Key).ToArray() : [];
	}

	private static void AddFileLocalTypes(
		INamespaceSymbol ns, IAssemblySymbol assembly, Dictionary<TypeKey, Dictionary<string, HashSet<IAssemblySymbol>>> declared)
	{
		foreach (var type in ns.GetTypeMembers())
		{
			var metadataName = type.MetadataName;
			if (!IsFileLocal(type, metadataName))
				continue;

			// The part before the hash, "<Name>", and the name with its arity.
			var key = new TypeKey(
				assembly.Identity.Name, NamespaceName(type),
				$"{metadataName[..(metadataName.IndexOf('>', StringComparison.Ordinal) + 1)]}{type.Name}`{type.Arity}");
			if (!declared.TryGetValue(key, out var byMetadataName))
				declared[key] = byMetadataName = new(StringComparer.Ordinal);
			if (!byMetadataName.TryGetValue(metadataName, out var assemblies))
				byMetadataName[metadataName] = assemblies = new(SymbolEqualityComparer.Default);
			assemblies.Add(assembly);
		}

		foreach (var nested in ns.GetNamespaceMembers())
			AddFileLocalTypes(nested, assembly, declared);
	}

	// Names that the compiler makes up, such as <Module>, start with '<' too, but Name has the same start there.
	private static bool IsFileLocal(INamedTypeSymbol type, string metadataName)
		=> metadataName.StartsWith('<') && !metadataName.StartsWith(type.Name, StringComparison.Ordinal);

	private static string NamespaceName(INamedTypeSymbol type)
		=> type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;

	private readonly record struct TypeKey(string Assembly, string Namespace, string MetadataName);
}
