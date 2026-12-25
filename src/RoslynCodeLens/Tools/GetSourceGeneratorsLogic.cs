using Microsoft.CodeAnalysis;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

public static class GetSourceGeneratorsLogic
{
    internal const string UnknownGenerator = GeneratorNames.Unknown;

    /// <summary>
    /// Groups a project's real source-generator output by the generator that produced it.
    ///
    /// Uses <see cref="Project.GetSourceGeneratedDocumentsAsync"/> rather than sniffing syntax-tree
    /// paths for an <c>obj/</c> segment. The old path heuristic was wrong in both directions: it
    /// swept in MSBuild-authored intermediates that no generator produced (AssemblyInfo.cs,
    /// GlobalUsings.g.cs, .AssemblyAttributes.cs), and it could not name the generator, reporting
    /// "Unknown" — or, once real generators started running, whichever path segment happened to
    /// have no dot in it, e.g. "Components" for the Razor generator (issue #399).
    /// </summary>
    public static async Task<IReadOnlyList<SourceGeneratorInfo>> ExecuteAsync(
        LoadedSolution loaded, string? project, CancellationToken ct = default)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);
        var results = new List<SourceGeneratorInfo>();

        foreach (var proj in loaded.Solution.Projects)
        {
            if (!filter.Matches(proj.Name))
                continue;

            var generated = await proj.GetSourceGeneratedDocumentsAsync(ct).ConfigureAwait(false);

            var identities = GeneratorNames.GetIdentities(proj);
            var generatedBase = GeneratorNames.GetGeneratedFilesBase(proj);
            var byGenerator = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var document in generated)
            {
                var generatorName = GeneratorNames.Resolve(identities, document.FilePath, document.HintName, generatedBase);
                if (!byGenerator.TryGetValue(generatorName, out var files))
                {
                    files = new List<string>();
                    byGenerator[generatorName] = files;
                }
                files.Add(document.FilePath ?? document.HintName);
            }

            foreach (var (generatorName, files) in byGenerator)
            {
                files.Sort(StringComparer.Ordinal);
                results.Add(new SourceGeneratorInfo(generatorName, proj.Name, files.Count, files));
            }
        }

        return results;
    }
}
