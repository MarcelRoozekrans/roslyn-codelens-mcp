using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

// Tells the `file` types of one name apart, and matches those that the target frameworks of a project each declare.
// The metadata name of a file-local type holds its file, "<Name>F" + a hash of the path + "__Type". A file that two
// target frameworks compile gives both the same metadata name. A generated file does not, because its path has the
// framework in it (obj/Debug/net10.0/...). The types that are not in every build with that type and file name are one type
// too when no build has two of them. When one has, it is unclear which belong together and all of them stay types of their
// own, because a tool that lists a type twice hides nothing.
// The builds are the compilations of one assembly name, as in the rest of the index, so they include projects that share
// it. The builds of a referenced assembly are matched in the same way, since a package has one per target framework too,
// and so is a compiled copy of a project, which can be built from another path.
// A compiled type has only "Name", in which every character but a letter or digit is "_". Built from another
// path, it matches a source type by that, unless source files with different names share it.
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
			var declared = new Dictionary<TypeKey, List<Declaration>>();
			foreach (var assembly in builds)
				AddFileLocalTypes(assembly.GlobalNamespace, assembly, declared);

			foreach (var (key, declarations) in declared)
			{
				foreach (var ofOneFile in PerFileName(declarations))
				{
					var metadataNames = NamesOfOneType(ofOneFile);
					foreach (var metadataName in metadataNames)
						sameType[key with { MetadataName = metadataName }] = metadataNames;
				}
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

	private static IEnumerable<IEnumerable<Declaration>> PerFileName(List<Declaration> declarations)
	{
		var bySourceFile = declarations.Where(d => d.SourceFile is not null).GroupBy(d => d.SourceFile, StringComparer.Ordinal).ToList();
		return bySourceFile.Count > 1 ? bySourceFile : [declarations];
	}

	// The names that are not in every build, if there are several and no build has two of them.
	private static string[] NamesOfOneType(IEnumerable<Declaration> declarations)
	{
		var byMetadataName = declarations.ToLookup(d => d.MetadataName, d => d.Build, StringComparer.Ordinal);
		if (byMetadataName.Count < 2)
			return [];

		var builds = byMetadataName.SelectMany(n => n).Distinct<IAssemblySymbol>(SymbolEqualityComparer.Default).Count();
		var left = byMetadataName.Where(n => n.Count() < builds).ToList();
		var seen = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
		return left.Count > 1 && left.TrueForAll(n => n.All(seen.Add)) ? left.ConvertAll(n => n.Key).ToArray() : [];
	}

	private static void AddFileLocalTypes(
		INamespaceSymbol ns, IAssemblySymbol build, Dictionary<TypeKey, List<Declaration>> declared)
	{
		foreach (var type in ns.GetTypeMembers())
		{
			var metadataName = type.MetadataName;
			if (!IsFileLocal(type, metadataName))
				continue;

			// The part before the hash, "<Name>", and the name with its arity.
			var key = new TypeKey(
				build.Identity.Name, NamespaceName(type),
				$"{metadataName[..(metadataName.IndexOf('>', StringComparison.Ordinal) + 1)]}{type.Name}`{type.Arity}");
			if (!declared.TryGetValue(key, out var declarations))
				declared[key] = declarations = [];
			var sourceFile = type.DeclaringSyntaxReferences is [var syntax, ..] ? Path.GetFileName(syntax.SyntaxTree.FilePath) : null;
			declarations.Add(new Declaration(metadataName, sourceFile, build));
		}

		foreach (var nested in ns.GetNamespaceMembers())
			AddFileLocalTypes(nested, build, declared);
	}

	/// <summary>Whether a type, in source or compiled, is file-local or nested in a type that is.</summary>
	public static bool IsInFileLocalType(INamedTypeSymbol type)
	{
		while (type.ContainingType is { } outer)
			type = outer;
		return IsFileLocal(type, type.MetadataName);
	}

	// Names that the compiler makes up, such as <Module>, start with '<' too, but Name has the same start there.
	private static bool IsFileLocal(INamedTypeSymbol type, string metadataName)
		=> metadataName.StartsWith('<') && !metadataName.StartsWith(type.Name, StringComparison.Ordinal);

	private static string NamespaceName(INamedTypeSymbol type)
		=> type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;

	private readonly record struct Declaration(string MetadataName, string? SourceFile, IAssemblySymbol Build);

	private readonly record struct TypeKey(string Assembly, string Namespace, string MetadataName);
}
