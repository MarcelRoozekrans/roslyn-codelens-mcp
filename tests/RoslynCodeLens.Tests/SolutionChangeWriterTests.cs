using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Disk-write path hardening (review findings 1, 4, 8): freshness precheck against the
/// snapshot, atomic-ish batch write with rollback, and encoding/BOM preservation.
/// </summary>
public class SolutionChangeWriterTests : IDisposable
{
    private readonly string _dir;

    public SolutionChangeWriterTests()
        => _dir = Directory.CreateTempSubdirectory("solution-change-writer-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* leave for the OS temp cleaner */ }
        GC.SuppressFinalize(this);
    }

    private string PathOf(string name) => Path.Combine(_dir, name);

    private static string Source(string className)
        => $"namespace WriterDemo;\npublic class {className}\n{{\n    public int Value;\n}}\n";

    private static Solution WithReplacedText(
        Solution solution, string filePath, string oldValue, string newValue)
    {
        var docId = solution.GetDocumentIdsWithFilePath(filePath).Single();
        var text = solution.GetDocument(docId)!
            .GetTextAsync(CancellationToken.None).GetAwaiter().GetResult().ToString();
        return solution.WithDocumentText(
            docId, SourceText.From(text.Replace(oldValue, newValue, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task StaleDiskFile_AbortsWholeWrite_NoFileTouched()
    {
        var pathA = PathOf("A.cs");
        var pathB = PathOf("B.cs");
        await File.WriteAllTextAsync(pathA, Source("Alpha"));
        await File.WriteAllTextAsync(pathB, Source("Beta"));
        var (loaded, _) = RenameTestWorkspace.Create(
            (pathA, Source("Alpha")), (pathB, Source("Beta")));

        // Concurrent edit lands on B AFTER the snapshot was taken.
        var drifted = Source("Beta") + "// concurrent edit\n";
        await File.WriteAllTextAsync(pathB, drifted);

        var changed = WithReplacedText(loaded.Solution, pathA, "Alpha", "Alpha2");
        changed = WithReplacedText(changed, pathB, "Beta", "Beta2");

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Contains(pathB, result.StaleFiles);
        Assert.Empty(result.Documents);
        Assert.Equal(
            $"1 file(s) changed on disk after the solution snapshot was taken: {pathB}. Run rebuild_solution and retry.",
            result.RefusalReason());
        // The whole batch aborts: A (which WAS fresh) must not have been written either.
        Assert.Equal(Source("Alpha"), await File.ReadAllTextAsync(pathA));
        Assert.Equal(drifted, await File.ReadAllTextAsync(pathB));
    }

    [Fact]
    public async Task MissingDiskFile_CountsAsStale()
    {
        var path = PathOf("Gone.cs");
        var (loaded, _) = RenameTestWorkspace.Create((path, Source("Gone")));
        // File was never written to disk (or was deleted since the snapshot).

        var changed = WithReplacedText(loaded.Solution, path, "Gone", "Gone2");
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Contains(path, result.StaleFiles);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task LineEndingOnlyDrift_IsNotStale()
    {
        // Snapshot holds LF; disk holds the same content with CRLF. The freshness
        // comparison normalizes newlines, so this must NOT abort the write.
        var path = PathOf("Eol.cs");
        var lfSource = Source("Eol");                     // built with \n
        Assert.DoesNotContain("\r", lfSource, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, lfSource.Replace("\n", "\r\n", StringComparison.Ordinal));

        var (loaded, _) = RenameTestWorkspace.Create((path, lfSource));
        var changed = WithReplacedText(loaded.Solution, path, "Eol", "Eol2");

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        Assert.Empty(result.StaleFiles);
        Assert.Contains("class Eol2", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    /// <summary>
    /// Runs only on Windows: the injection relies on File.Move hitting a sharing violation
    /// on a target held open with FileShare.Read — POSIX rename() ignores open handles, so
    /// on Linux the move succeeds and no failure occurs. The platform-independent rollback
    /// coverage lives in <see cref="WriteAllWithRollback_MidBatchFailure_RestoresReplacedFiles"/>.
    /// </summary>
    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "File sharing-violation semantics are Windows-only (POSIX rename ignores open handles).";
        }
    }

    [WindowsOnlyFact]
    public async Task MidBatchFailure_RollsBackReplacedFiles_AndLeavesNoTempLitter()
    {
        var pathA = PathOf("A.cs");
        var pathB = PathOf("B.cs");
        var pathC = PathOf("C.cs");
        await File.WriteAllTextAsync(pathA, Source("Alpha"));
        await File.WriteAllTextAsync(pathB, Source("Beta"));
        await File.WriteAllTextAsync(pathC, Source("Gamma"));
        var (loaded, _) = RenameTestWorkspace.Create(
            (pathA, Source("Alpha")), (pathB, Source("Beta")), (pathC, Source("Gamma")));

        var changed = WithReplacedText(loaded.Solution, pathA, "Alpha", "Alpha2");
        changed = WithReplacedText(changed, pathB, "Beta", "Beta2");
        changed = WithReplacedText(changed, pathC, "Gamma", "Gamma2");

        // Hold C open denying writers/deleters (readers allowed, so the freshness precheck
        // can still verify it): File.Move onto C fails mid-batch with a sharing violation.
        IOException ex;
        using (new FileStream(pathC, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ex = await Assert.ThrowsAsync<IOException>(() =>
                SolutionChangeWriter.WriteChangesToDiskAsync(
                    changed, loaded.Solution, CancellationToken.None));
        }

        Assert.Contains(pathC, ex.Message, StringComparison.Ordinal);
        Assert.Contains("rolled back", ex.Message, StringComparison.OrdinalIgnoreCase);
        // Every already-replaced file was restored; nothing on disk changed.
        Assert.Equal(Source("Alpha"), await File.ReadAllTextAsync(pathA));
        Assert.Equal(Source("Beta"), await File.ReadAllTextAsync(pathB));
        Assert.Equal(Source("Gamma"), await File.ReadAllTextAsync(pathC));
        // No temp litter: exactly the three source files remain.
        Assert.Equal(3, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task WriteAllWithRollback_MidBatchFailure_RestoresReplacedFiles()
    {
        // Platform-independent rollback coverage at the mechanism level: after the freshness
        // precheck, a mid-batch failure is only reachable via platform-dependent races at the
        // public API (see the Windows-only test above), so the failing plan is injected
        // directly — its target's "directory" is an existing regular file, which makes
        // Directory.CreateDirectory throw IOException on every OS.
        var pathA = PathOf("A.cs");
        var pathB = PathOf("B.cs");
        var blocker = PathOf("blocker");
        await File.WriteAllTextAsync(pathA, Source("Alpha"));
        await File.WriteAllTextAsync(pathB, Source("Beta"));
        await File.WriteAllTextAsync(blocker, "not a directory");

        static SolutionChangeWriter.WritePlan Plan(string path, string content, byte[]? originalBytes)
            => new(path, [DocumentId.CreateNewId(ProjectId.CreateNewId())],
                SourceText.From(content), new UTF8Encoding(false), originalBytes);

        var plans = new List<SolutionChangeWriter.WritePlan>
        {
            Plan(pathA, Source("Alpha2"), await File.ReadAllBytesAsync(pathA)),
            Plan(pathB, Source("Beta2"), await File.ReadAllBytesAsync(pathB)),
            Plan(Path.Combine(blocker, "C.cs"), Source("Gamma2"), null),
        };

        var ex = Assert.Throws<IOException>(
            () => SolutionChangeWriter.WriteAllWithRollback(plans, CancellationToken.None));

        Assert.Contains("C.cs", ex.Message, StringComparison.Ordinal);
        Assert.Contains("rolled back", ex.Message, StringComparison.OrdinalIgnoreCase);
        // A and B were replaced before the failure and must be restored byte-exact.
        Assert.Equal(Source("Alpha"), await File.ReadAllTextAsync(pathA));
        Assert.Equal(Source("Beta"), await File.ReadAllTextAsync(pathB));
        // No temp litter: A.cs, B.cs, and the blocker file remain.
        Assert.Equal(3, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task PreCancelledToken_WritesNothing_AndLeavesNoTempLitter()
    {
        var path = PathOf("Cancel.cs");
        await File.WriteAllTextAsync(path, Source("Cancel"));
        var (loaded, _) = RenameTestWorkspace.Create((path, Source("Cancel")));
        var changed = WithReplacedText(loaded.Solution, path, "Cancel", "Cancel2");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, cts.Token));

        Assert.Equal(Source("Cancel"), await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Utf8BomFile_KeepsBomAfterWrite()
    {
        var path = PathOf("Bom.cs");
        await File.WriteAllTextAsync(path, Source("Bom"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        // Load from disk so the document's SourceText captures the BOM'd encoding,
        // mirroring MSBuildWorkspace's file loader.
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);

        var changed = WithReplacedText(loaded.Solution, path, "Bom", "Bom2");
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.True(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "UTF-8 BOM must be preserved on rewrite");
        Assert.Contains("class Bom2", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Utf8NoBomFile_StaysBomLessAfterWrite()
    {
        var path = PathOf("NoBom.cs");
        await File.WriteAllTextAsync(path, Source("NoBom"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);

        var changed = WithReplacedText(loaded.Solution, path, "NoBom", "NoBom2");
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "a BOM must not be introduced on a file that had none");
        Assert.Contains("class NoBom2", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuccessfulWrite_ReturnsChangedDocumentPairs()
    {
        var pathA = PathOf("A.cs");
        var pathB = PathOf("B.cs");
        await File.WriteAllTextAsync(pathA, Source("Alpha"));
        await File.WriteAllTextAsync(pathB, Source("Beta"));
        var (loaded, _) = RenameTestWorkspace.Create(
            (pathA, Source("Alpha")), (pathB, Source("Beta")));

        // Only A changes; B stays untouched and must not appear in Documents.
        var changed = WithReplacedText(loaded.Solution, pathA, "Alpha", "Alpha2");
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        var doc = Assert.Single(result.Documents);
        Assert.Equal(loaded.Solution.GetDocumentIdsWithFilePath(pathA).Single(), doc.Id);
        Assert.Contains("class Alpha2", doc.Text.ToString(), StringComparison.Ordinal);
    }

    private const string Worker = "namespace Demo;\n\npublic class Worker\n{\n    public int Run(int count) => count;\n}\n";

    private const string Split =
        "namespace Demo;\n\npublic static class Split\n{\n#if NET48\n" +
        "    public static int Old(Worker worker) => worker.Run(48);\n#else\n" +
        "    public static int New(Worker worker) => worker.Run(10);\n#endif\n" +
        "    public static int Both(Worker worker) => worker.Run(1) + worker.Run(2);\n}\n";

    private async Task<(LoadedSolution Loaded, SymbolResolver Resolver, string SplitPath)> MultiTargetedAsync()
    {
        var workerPath = PathOf("Worker.cs");
        var splitPath = PathOf("Split.cs");
        await File.WriteAllTextAsync(workerPath, Worker).ConfigureAwait(false);
        await File.WriteAllTextAsync(splitPath, Split).ConfigureAwait(false);
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [("net48", ["NET48"]), ("net10.0", [])],
            (workerPath, Worker), (splitPath, Split));
        return (loaded, resolver, splitPath);
    }

    private static Task<RenameSymbolResult> RenameRunAsync(
        LoadedSolution loaded, SymbolResolver resolver, bool preview)
        => RenameSymbolLogic.ExecuteAsync(
            loaded, resolver, "Worker.Run", "Execute",
            renameOverloads: true, renameInStrings: false, renameInComments: true,
            preview, force: false, commitToMemory: null, CancellationToken.None);

    [Fact]
    public async Task Apply_MultiTargetedFile_KeepsTheEditsOfEveryTargetFramework()
    {
        // #752: a multi-targeted file is one document per target framework. Each document holds
        // the rename of its own #if branch, so writing them one after another kept only the last.
        var (loaded, resolver, splitPath) = await MultiTargetedAsync();

        var result = await RenameRunAsync(loaded, resolver, preview: false);

        Assert.True(result.Applied, result.Message);
        var onDisk = await File.ReadAllTextAsync(splitPath);
        Assert.Equal(Split.Replace("worker.Run(", "worker.Execute(", StringComparison.Ordinal), onDisk);
    }

    [Fact]
    public async Task Preview_MultiTargetedFile_ReportsEachChangeOnce()
    {
        var (loaded, resolver, splitPath) = await MultiTargetedAsync();

        var result = await RenameRunAsync(loaded, resolver, preview: true);

        var splitEdits = result.Edits.Where(e => string.Equals(e.FilePath, splitPath, StringComparison.Ordinal)).ToList();
        Assert.Equal(4, splitEdits.Count);
        Assert.All(splitEdits, e => Assert.Equal("Execute", e.NewText));
        Assert.Equal([6, 8, 10, 10], splitEdits.Select(e => e.StartLine).Order());
        Assert.Equal(2, result.FilesChanged);
    }

    private async Task<(LoadedSolution Loaded, SymbolResolver Resolver, string Path)> HolderAsync(
        string source, bool net48First)
    {
        var path = PathOf("Holder.cs");
        await File.WriteAllTextAsync(path, source).ConfigureAwait(false);
        (string Framework, string[] Symbols) net48 = ("net48", ["NETFRAMEWORK"]);
        (string Framework, string[] Symbols) net10 = ("net10.0", ["NET"]);
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", net48First ? [net48, net10] : [net10, net48], (path, source));
        return (loaded, resolver, path);
    }

    [Theory]
    [InlineData("#if NETFRAMEWORK\n    string a = nameof(F) + nameof(F);\n#endif\n", true)]
    [InlineData("#if NETFRAMEWORK\n    string a = nameof(F) + nameof(F);\n#endif\n", false)]
    [InlineData("#if NETFRAMEWORK\n    string a = nameof(F);\n    string b = nameof(F);\n#endif\n", true)]
    [InlineData("#if NET\n    string a = nameof(F) + nameof(F);\n#endif\n", true)]
    [InlineData("#if NET\n    string a = nameof(F) + nameof(F);\n#endif\n", false)]
    [InlineData("#if NET\n    string a = nameof(F) + nameof(F);\n#else\n    string a = F + F;\n#endif\n", true)]
    public async Task Rename_SeveralOccurrencesInOneFrameworkOnlyRegion_IsAppliedAndListedOnce(string region, bool net48First)
    {
        // #832: the framework that leaves the region out sees it as one piece of disabled text.
        // Its edits have to come out the same as those of the framework that compiles the region.
        var source = "class C\n{\n    const string F = \"\";\n" + region + "}\n";
        var expected = source.Replace("F = ", "G = ", StringComparison.Ordinal)
            .Replace("(F)", "(G)", StringComparison.Ordinal)
            .Replace("F + F", "G + G", StringComparison.Ordinal);
        var (loaded, resolver, path) = await HolderAsync(source, net48First);

        Task<RenameSymbolResult> RunAsync(bool preview) => RenameSymbolLogic.ExecuteAsync(
            loaded, resolver, "C.F", "G",
            renameOverloads: false, renameInStrings: false, renameInComments: true,
            preview, force: false, commitToMemory: null, CancellationToken.None);

        var previewed = await RunAsync(preview: true);
        var applied = await RunAsync(preview: false);

        Assert.All(previewed.Edits, e => Assert.Equal("G", e.NewText));
        Assert.Equal(expected.Count(c => c == 'G') - source.Count(c => c == 'G'), previewed.Edits.Count);
        Assert.Equal(expected, TextEdits.Apply(source, previewed.Edits));
        Assert.True(applied.Applied, applied.Message);
        Assert.Equal(expected, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedFile_EditsDoNotDependOnWhichSyntaxNodesRoslynShares(bool unshareFirst, bool unshareSecond)
    {
        // #809: Roslyn's own diff takes two nodes for equal only when they are one object. Its
        // process-wide caches decide that, so the same two texts gave other edits now and then.
        // Annotating a token replaces it and every node above it, which is a cache without a hit.
        var (loaded, _, splitPath) = await MultiTargetedAsync();
        var target = Split.Replace("worker.Run(", "worker.Execute(", StringComparison.Ordinal);
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(splitPath);
        var changed = loaded.Solution;
        foreach (var (id, unshare) in ids.Zip([unshareFirst, unshareSecond]))
        {
            var root = (await changed.WithDocumentText(id, SourceText.From(target)).GetDocument(id)!.GetSyntaxRootAsync())!;
            changed = changed.WithDocumentSyntaxRoot(id, unshare
                ? root.ReplaceTokens(root.DescendantTokens(), (token, _) => token.WithAdditionalAnnotations(new SyntaxAnnotation()))
                : root);
        }

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.Equal([6, 8, 10, 10], edits.Select(e => e.StartLine));
        Assert.All(edits, e => Assert.Equal("Execute", e.NewText));
        Assert.True(result.Written, result.RefusalReason());
        Assert.Equal(target, await File.ReadAllTextAsync(splitPath));
    }

    [Theory]
    [InlineData("Both1", "Both2")]
    [InlineData("Both1", "Other")]
    [InlineData("Other", "Both1")]
    [InlineData("NotBoth", "Both1")]
    public async Task MultiTargetedFile_OneWordRewrittenDifferently_IsRefused(string first, string second)
    {
        // An edit is shortened to the characters that differ, "1" after "Both". That must not hide
        // that both target frameworks rewrite the same word.
        var (loaded, _, splitPath) = await MultiTargetedAsync();
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(splitPath);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From(Split.Replace("Both", first, StringComparison.Ordinal)))
            .WithDocumentText(ids[1], SourceText.From(Split.Replace("Both", second, StringComparison.Ordinal)));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Equal([splitPath], result.ConflictingFiles);
        Assert.Equal(Split, await File.ReadAllTextAsync(splitPath));
    }

    [Theory]
    [InlineData("A\u0301B", "C\u0301B", "A\u0301D")] // combining mark
    [InlineData("A\u200CB", "C\u200CB", "A\u200CD")] // formatting character
    [InlineData("A\u203FB", "C\u203FB", "A\u203FD")] // connector other than the underscore
    public async Task MultiTargetedFile_OneUnicodeIdentifierRewrittenDifferently_IsRefused(
        string name, string first, string second)
    {
        // What the compiler takes for one identifier is one word, or both edits would be merged
        // into a name that neither target framework asked for.
        var (loaded, _, path) = await HolderAsync($"class {name} {{ }}\n", net48First: true);
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(path);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From($"class {first} {{ }}\n"))
            .WithDocumentText(ids[1], SourceText.From($"class {second} {{ }}\n"));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Equal([path], result.ConflictingFiles);
    }

    [Theory]
    // Equal lines of which each target framework rewrites another: every edit stays on its own line.
    [InlineData("y();\ny();\ny(y);\n", "y();\nRen();\ny(y);\n", "Ren();\ny();\nRen(Ren);\n", "Ren();\nRen();\nRen(Ren);\n")]
    [InlineData("y, y, y;\n", "y, Ren, y;\n", "Ren, y, Ren;\n", "Ren, Ren, Ren;\n")]
    // The new name is in the file already, so a renamed line equals its neighbour.
    [InlineData("z y}\ny y}\n", "z z}\nz y}\n", "z z}\ny y}\n", "z z}\nz y}\n")]
    // Shortened, both edits insert behind the F. They are one edit, so no order can mix them up.
    [InlineData("int F;\n", "int FF;\n", "int F, G;\n", "int FF, G;\n")]
    public async Task MultiTargetedFile_EditsThatDoNotOverlap_AreMerged(
        string original, string first, string second, string expected)
    {
        var path = PathOf("Merge.cs");
        await File.WriteAllTextAsync(path, original);
        var (loaded, _) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [("net48", ["NET48"]), ("net10.0", [])], (path, original));
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(path);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From(first))
            .WithDocumentText(ids[1], SourceText.From(second));

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.Equal(edits.Count, edits.Select(e => (e.StartLine, e.StartColumn)).Distinct().Count());
        Assert.Equal(expected, TextEdits.Apply(original, edits));
        Assert.True(result.Written, result.RefusalReason());
        Assert.Equal(expected, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Preview_LargeFile_EditCoversOnlyTheChangedSpan()
    {
        // #751: SourceText.GetTextChanges over two unrelated texts returns one change spanning the
        // whole file, so every edit carried the entire file.
        var workerPath = PathOf("Worker.cs");
        var bigPath = PathOf("Big.cs");
        var big = new StringBuilder("namespace Demo;\n\npublic static class Big\n{\n");
        big.Append("    public static int Call(Worker worker) => worker.Run(1);\n");
        for (var i = 0; i < 1000; i++)
            big.Append("    public static int M").Append(i).Append("(int value) => value + ").Append(i).Append(";\n");
        big.Append("}\n");
        var (loaded, resolver) = RenameTestWorkspace.Create((workerPath, Worker), (bigPath, big.ToString()));

        var result = await RenameRunAsync(loaded, resolver, preview: true);

        var edit = Assert.Single(result.Edits, e => string.Equals(e.FilePath, bigPath, StringComparison.Ordinal));
        Assert.Equal("Execute", edit.NewText);
        Assert.Equal(5, edit.StartLine);
        Assert.Equal(5, edit.EndLine);
    }

    [Fact]
    public async Task MultiTargetedFile_WithOverlappingDifferentEdits_IsRefusedUntouched()
    {
        // Two target frameworks that rewrite the same span differently cannot both be written.
        var (loaded, _, splitPath) = await MultiTargetedAsync();
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(splitPath);
        Assert.Equal(2, ids.Length);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From(Split.Replace("Both", "First", StringComparison.Ordinal)))
            .WithDocumentText(ids[1], SourceText.From(Split.Replace("Both", "Second", StringComparison.Ordinal)));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Equal([splitPath], result.ConflictingFiles);
        Assert.Empty(result.StaleFiles);
        Assert.Equal(Split, await File.ReadAllTextAsync(splitPath));
        Assert.Equal(
            "1 file(s) belong to several target frameworks whose edits overlap with different text, "
                + $"so no single file holds them all: {splitPath}.",
            result.RefusalReason());
    }

    [Fact]
    public async Task MultiTargetedFile_Written_CommitsTheMergedTextToEveryTargetFramework()
    {
        var (loaded, _, splitPath) = await MultiTargetedAsync();
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(splitPath);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From(Split.Replace("Old(", "Older(", StringComparison.Ordinal)));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(
            changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        Assert.Equal(ids.ToHashSet(), result.Documents.Select(d => d.Id).ToHashSet());
        Assert.All(result.Documents, d => Assert.Contains("Older(", d.Text.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_UnmergeableFile_ListsAChangeBothDocumentsMakeOnce()
    {
        var (loaded, _, splitPath) = await MultiTargetedAsync();
        var ids = loaded.Solution.GetDocumentIdsWithFilePath(splitPath);
        var shared = Split.Replace("Both(", "Common(", StringComparison.Ordinal);
        var changed = loaded.Solution
            .WithDocumentText(ids[0], SourceText.From(shared.Replace("worker.Run(1)", "worker.Run(11)", StringComparison.Ordinal)))
            .WithDocumentText(ids[1], SourceText.From(shared.Replace("worker.Run(1)", "worker.Run(12)", StringComparison.Ordinal)));

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.Equal(
            ["1@10:58", "2@10:58", "Common@10:23"],
            edits.Select(e => $"{e.NewText}@{e.StartLine}:{e.StartColumn}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Preview_DocumentsWithDifferentOriginals_PlaceEachChangeInItsOwnText()
    {
        // One path loaded with different text per project, as when the file changed between two
        // projects' loads. Each change has to be located in the text it was made against.
        var path = PathOf("Drift.cs");
        const string first = "class Drift { }\n";
        const string second = "// one\n// two\nclass Drift { }\n";
        var (loaded, _) = RenameTestWorkspace.CreateCompilations(
            ("Demo(net48)", "Demo", ["NET48"], [(path, first)]),
            ("Demo(net10.0)", "Demo", [], [(path, second)]));
        var changed = loaded.Solution;
        foreach (var id in loaded.Solution.GetDocumentIdsWithFilePath(path))
        {
            var text = (await loaded.Solution.GetDocument(id)!.GetTextAsync()).ToString();
            changed = changed.WithDocumentText(id, SourceText.From(text.Replace("Drift", "Moved", StringComparison.Ordinal)));
        }

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.Equal([1, 3], edits.Select(e => e.StartLine).Order());
        Assert.All(edits, e => Assert.Equal(7, e.StartColumn));
    }

    [CaseSensitiveVolumeFact]
    public async Task Written_CommitsOnlyToTheDocumentWithTheExactPath()
    {
        // Foo.cs and foo.cs are two files on a case-sensitive file system; the text written to one
        // must not be committed to the other.
        var upper = PathOf("Foo.cs");
        var lower = PathOf("foo.cs");
        await File.WriteAllTextAsync(upper, Source("Upper"));
        await File.WriteAllTextAsync(lower, Source("Lower"));
        var (loaded, _) = RenameTestWorkspace.Create((upper, Source("Upper")), (lower, Source("Lower")));
        var upperId = loaded.Solution.Projects.Single().Documents.Single(d => string.Equals(d.FilePath, upper, StringComparison.Ordinal)).Id;
        var changed = loaded.Solution.WithDocumentText(upperId, SourceText.From(Source("Upper2")));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.True(result.Written);
        Assert.Equal(upperId, Assert.Single(result.Documents).Id);
        Assert.Equal(Source("Lower"), await File.ReadAllTextAsync(lower));
    }

    private static Solution AddToEveryProject(Solution solution, string path, Func<int, string> textOf)
    {
        var index = 0;
        foreach (var projectId in solution.ProjectIds.ToList())
        {
            solution = solution.AddDocument(
                DocumentId.CreateNewId(projectId), Path.GetFileName(path), SourceText.From(textOf(index)), filePath: path);
            index++;
        }
        return solution;
    }

    [Fact]
    public async Task AddedFile_InEveryTargetFramework_IsPreviewedAndWrittenOnce()
    {
        var (loaded, _, _) = await MultiTargetedAsync();
        var path = PathOf("Added.cs");
        var changed = AddToEveryProject(loaded.Solution, path, _ => Source("Added"));

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        var edit = Assert.Single(edits);
        Assert.Equal((path, Source("Added")), (edit.FilePath, edit.NewText));
        Assert.True(result.Written);
        Assert.Equal(2, result.Documents.Count);
        Assert.Equal(Source("Added"), await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task AddedFile_WithADifferentTextPerTargetFramework_IsPreviewedPerTextAndRefused()
    {
        var (loaded, _, _) = await MultiTargetedAsync();
        var path = PathOf("Added.cs");
        var changed = AddToEveryProject(loaded.Solution, path, i => Source($"Added{i}"));

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, loaded.Solution, CancellationToken.None);
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.Equal([Source("Added0"), Source("Added1")], edits.Select(e => e.NewText).Order(StringComparer.Ordinal));
        Assert.False(result.Written);
        Assert.Equal([path], result.ConflictingFiles);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AddedFile_OverAnExistingFile_IsStale()
    {
        var path = PathOf("Existing.cs");
        await File.WriteAllTextAsync(path, "// already here\n");
        var (loaded, _) = RenameTestWorkspace.Create((PathOf("Other.cs"), Source("Other")));
        var changed = AddToEveryProject(loaded.Solution, path, _ => Source("Existing"));

        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, loaded.Solution, CancellationToken.None);

        Assert.False(result.Written);
        Assert.Equal([path], result.StaleFiles);
        Assert.Equal("// already here\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task DocumentWithoutAFilePath_IsPreviewedButNotWritten()
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var projectId = ProjectId.CreateNewId();
        solution = solution.AddProject(projectId, "NoPath", "NoPath", LanguageNames.CSharp);
        var docId = DocumentId.CreateNewId(projectId);
        solution = solution.AddDocument(docId, "Script.cs", SourceText.From(Source("Script")));
        var changed = solution.WithDocumentText(docId, SourceText.From(Source("Script2")));

        var edits = await SolutionChangeWriter.ExtractTextEditsAsync(changed, solution, CancellationToken.None);
        var result = await SolutionChangeWriter.WriteChangesToDiskAsync(changed, solution, CancellationToken.None);

        Assert.All(edits, e => Assert.Equal("", e.FilePath));
        Assert.Equal(Source("Script2"), TextEdits.Apply(Source("Script"), edits));
        Assert.True(result.Written);
        Assert.Empty(result.Documents);
    }

    [Fact]
    public void RefusalReason_NamesStaleThenConflictingFiles()
    {
        var result = new SolutionWriteResult(false, ["a.cs"], [], ["b.cs"]);

        Assert.Equal(
            "1 file(s) changed on disk after the solution snapshot was taken: a.cs. Run rebuild_solution and retry. "
                + "1 file(s) belong to several target frameworks whose edits overlap with different text, "
                + "so no single file holds them all: b.cs.",
            result.RefusalReason());
    }

    [Fact]
    public async Task ApplyCodeAction_OverAFileChangedOnDisk_IsRefusedWithTheStaleFile()
    {
        const string source = "namespace Demo;\npublic class Calc\n{\n    public int Value() => 1;\n}\n";
        var path = PathOf("Calc.cs");
        await File.WriteAllTextAsync(path, source);
        var (loaded, _) = RenameTestWorkspace.Create((path, source));
        await File.WriteAllTextAsync(path, source + "// concurrent edit\n");
        var project = loaded.Solution.Projects.Single();
        var document = project.Documents.Single();
        var compilation = loaded.Compilations[project.Id];
        const string title = "Replace 'Value' with property";

        var result = await CodeActionRunner.ApplyActionAsync(
            project, document, compilation, line: 4, column: 16, endLine: null, endColumn: null,
            title, preview: false, commitToMemory: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(
            $"Refused to write: no files were written. 1 file(s) changed on disk after the solution snapshot was taken: {path}. "
                + "Run rebuild_solution and retry.",
            result.ErrorMessage);
        Assert.EndsWith("// concurrent edit\n", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConflictGate_CompilesTheMergedTextInEveryTargetFramework()
    {
        // The change edits only net10.0's document. The merged text is written to the file and so
        // reaches net48 as well, where OnlyNew does not exist: the gate has to see that error.
        var onlyNewPath = PathOf("OnlyNew.cs");
        var usePath = PathOf("Use.cs");
        const string onlyNew = "#if !NET48\npublic class OnlyNew { }\n#endif\n";
        const string use = "public class Use { }\n";
        await File.WriteAllTextAsync(onlyNewPath, onlyNew);
        await File.WriteAllTextAsync(usePath, use);
        var (loaded, _) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [("net48", ["NET48"]), ("net10.0", [])], (onlyNewPath, onlyNew), (usePath, use));
        var net10 = loaded.Solution.Projects.Single(p => string.Equals(p.Name, "Demo(net10.0)", StringComparison.Ordinal));
        var useId = net10.Documents.Single(d => string.Equals(d.FilePath, usePath, StringComparison.Ordinal)).Id;
        var changed = loaded.Solution.WithDocumentText(useId, SourceText.From("public class Use { OnlyNew value; }\n"));

        var outcome = await SolutionChangeSafety.PreviewOrApplyAsync(
            loaded, changed, "edit", preview: false, force: false,
            _ => "applied", commitToMemory: null, CancellationToken.None);

        Assert.False(outcome.Applied);
        var conflict = Assert.Single(outcome.Conflicts);
        Assert.Equal("CS0246", conflict.Id);
        Assert.Equal(use, await File.ReadAllTextAsync(usePath));
    }

    [Fact]
    public async Task FileLoadedWithDifferentTextPerProject_IsRefusedAsStale_EvenIfOnlyOneDocumentChanged()
    {
        // The file changed on disk between the two projects' loads. The change edits only the
        // document that still matches disk, but the written text would also reach the other one,
        // so the write is refused as stale, with rebuild_solution as the way out.
        var path = PathOf("Drift.cs");
        const string current = "class Drift { }\n";
        const string older = "// older\nclass Drift { }\n";
        await File.WriteAllTextAsync(path, current);
        var (loaded, _) = RenameTestWorkspace.CreateCompilations(
            ("Demo(net48)", "Demo", ["NET48"], [(path, older)]),
            ("Demo(net10.0)", "Demo", [], [(path, current)]));
        var net10 = loaded.Solution.Projects.Single(p => string.Equals(p.Name, "Demo(net10.0)", StringComparison.Ordinal));
        var changed = loaded.Solution.WithDocumentText(
            net10.Documents.Single().Id, SourceText.From("class Moved { }\n"));

        var outcome = await SolutionChangeSafety.PreviewOrApplyAsync(
            loaded, changed, "edit", preview: false, force: true,
            _ => "applied", commitToMemory: null, CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Equal(
            $"Refused to apply: no files were written. 1 file(s) changed on disk after the solution snapshot was taken: {path}. "
                + "Run rebuild_solution and retry.",
            outcome.Message);
        Assert.Equal(current, await File.ReadAllTextAsync(path));
    }

    /// <summary>
    /// Runs only off Windows, where the server treats paths as case-sensitive, and only where the temp
    /// volume keeps two paths that differ only in case apart: macOS volumes usually do not.
    /// Elsewhere the test is reported as Skipped, not as a pass that checked nothing.
    /// </summary>
    private sealed class CaseSensitiveVolumeFactAttribute : FactAttribute
    {
        public CaseSensitiveVolumeFactAttribute()
        {
            // SolutionLoader.PathComparer ignores case on Windows whatever the volume does.
            if (OperatingSystem.IsWindows())
                Skip = "Paths that differ only in case name one file on Windows.";
            else if (!TempVolumeIsCaseSensitive())
                Skip = "The temp volume treats paths that differ only in case as one file.";
        }

        private static bool TempVolumeIsCaseSensitive()
        {
            var dir = Directory.CreateTempSubdirectory("case-probe-").FullName;
            try
            {
                File.WriteAllText(Path.Combine(dir, "probe"), "");
                return !File.Exists(Path.Combine(dir, "PROBE"));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
