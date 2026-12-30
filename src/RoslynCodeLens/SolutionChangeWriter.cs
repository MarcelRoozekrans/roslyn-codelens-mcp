using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;

namespace RoslynCodeLens;

/// <summary>
/// Outcome of <see cref="SolutionChangeWriter.WriteChangesToDiskAsync"/>. Either the batch was
/// refused and nothing was touched, or every file was written and <see cref="Documents"/> lists the
/// written documents so callers can commit them to the in-memory solution. A refusal names
/// its cause: <see cref="StaleFiles"/> changed on disk after the solution snapshot was taken, and
/// <see cref="ConflictingFiles"/> are multi-targeted files whose target frameworks rewrite the
/// same span differently, so no single text holds both.
/// </summary>
public sealed record SolutionWriteResult(
    bool Written,
    IReadOnlyList<string> StaleFiles,
    IReadOnlyList<WrittenDocument> Documents,
    IReadOnlyList<string> ConflictingFiles)
{
    /// <summary>
    /// Why the batch was refused, for a tool's message: the stale files, then the conflicting
    /// ones. Neither is overridable by force: the text that would be written is not one the
    /// snapshot can vouch for.
    /// </summary>
    public string RefusalReason()
    {
        var reasons = new List<string>();
        if (StaleFiles.Count > 0)
        {
            reasons.Add($"{StaleFiles.Count} file(s) changed on disk after the solution snapshot was taken: " +
                $"{string.Join(", ", StaleFiles)}. Run rebuild_solution and retry.");
        }

        if (ConflictingFiles.Count > 0)
        {
            reasons.Add($"{ConflictingFiles.Count} file(s) belong to several target frameworks whose edits " +
                $"overlap with different text, so no single file holds them all: {string.Join(", ", ConflictingFiles)}.");
        }

        return string.Join(" ", reasons);
    }
}

/// <summary>
/// Optional post-write hook: receives exactly the documents that were written
/// to disk so the caller can commit them to the in-memory snapshot immediately
/// (see <see cref="SolutionManager.CommitDocumentTextsAsync"/>) instead of waiting out the file
/// watcher's debounce. Null when no manager is available (unit tests). Lives beside the writer
/// because every tool that writes shares this contract.
/// </summary>
public delegate Task CommitWrittenDocuments(
    IReadOnlyList<WrittenDocument> documents, CancellationToken ct);

/// <summary>
/// Shared write path for tools that produce a changed Solution (apply_code_action,
/// rename_symbol): diff extraction for previews and document writes for apply mode.
/// </summary>
public static class SolutionChangeWriter
{
    /// <summary>
    /// Pushes freshly written texts into the in-memory snapshot so a query issued right after a
    /// write sees them, rather than waiting out the file watcher's debounce.
    /// <para>
    /// Nothing here may fail the operation that called it. By the time this runs the files are
    /// already written and that is irreversible, so every outcome — including cancellation —
    /// degrades to a returned warning. Letting an <see cref="OperationCanceledException"/> escape
    /// would report "cancelled" for work that already changed the user's files, inviting a retry
    /// over edits that landed.
    /// </para>
    /// <para>
    /// Documents the snapshot doesn't know about (a code action that ADDED a file) are skipped by
    /// <see cref="SolutionManager.CommitDocumentTextsAsync"/>; those surface once the watcher
    /// rebuild picks the new file up, which the returned warning notes.
    /// </para>
    /// </summary>
    public static async Task<string?> CommitAsync(
        CommitWrittenDocuments? commitToMemory, SolutionWriteResult write, CancellationToken ct)
    {
        if (commitToMemory == null || write.Documents.Count == 0)
            return null;

        try
        {
            await commitToMemory(write.Documents, ct).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "changes were written, but the in-memory snapshot refresh was cancelled; " +
                "queries may briefly see stale text until the file watcher catches up, " +
                "or run rebuild_solution.";
        }
        catch (Exception ex)
        {
            return "changes were written, but refreshing the in-memory snapshot failed " +
                $"({ex.Message}); queries may briefly see stale text until the file watcher " +
                "catches up, or run rebuild_solution.";
        }
    }

    /// <summary>
    /// The edits that turn <paramref name="originalSolution"/> into <paramref name="changedSolution"/>,
    /// one set per file. Each edit covers only the span that changed (#751), and a multi-targeted
    /// file, which is one document per target framework, is reported once with the edits of every
    /// target framework merged (#752). Where those edits overlap and differ, the edits of each
    /// document are listed as they are, so a preview still shows what every target framework wants;
    /// <see cref="WriteChangesToDiskAsync"/> refuses such a file.
    /// </summary>
    public static async Task<List<TextEdit>> ExtractTextEditsAsync(
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        var edits = new List<TextEdit>();

        foreach (var file in await CollectFileChangesAsync(changedSolution, originalSolution, ct).ConfigureAwait(false))
        {
            if (file.IsAdded)
            {
                foreach (var text in file.AddedTexts)
                    edits.Add(new TextEdit(file.FilePath, 1, 1, 1, 1, text.ToString()));
                continue;
            }

            if (file.Merged != null)
            {
                AddEdits(edits, file.FilePath, file.OriginalText!, file.Merged);
                continue;
            }

            // Unmergeable: list what each document wants, each against its own original text,
            // and a change several documents make once.
            var fileEdits = new List<TextEdit>();
            foreach (var (original, changes) in file.PerDocument)
                AddEdits(fileEdits, file.FilePath, original, changes);
            var seen = new HashSet<TextEdit>();
            foreach (var edit in fileEdits)
            {
                if (seen.Add(edit))
                    edits.Add(edit);
            }
        }

        return edits;
    }

    /// <summary>
    /// The solution that writing <paramref name="changedSolution"/> produces: every changed file
    /// that can be merged carries its merged text in every one of its documents, including target
    /// frameworks whose document the change left alone. That is what lands on disk and in the
    /// snapshot, so a check of the change, such as the compiler-error gate, has to look at this
    /// solution and not at the per-document fork. A file that cannot be merged is left as it is;
    /// <see cref="WriteChangesToDiskAsync"/> refuses it.
    /// </summary>
    public static async Task<Solution> PlanWrittenSolutionAsync(
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        var planned = changedSolution;
        foreach (var file in await CollectFileChangesAsync(changedSolution, originalSolution, ct).ConfigureAwait(false))
        {
            if (file.IsAdded || file.Merged == null || file.FilePath.Length == 0)
                continue;

            foreach (var id in file.DocumentIds)
                planned = planned.WithDocumentText(id, file.NewText!);
        }

        return planned;
    }

    private static void AddEdits(
        List<TextEdit> edits, string filePath, SourceText original, IEnumerable<TextChange> changes)
    {
        foreach (var change in changes)
        {
            var startPos = original.Lines.GetLinePosition(change.Span.Start);
            var endPos = original.Lines.GetLinePosition(change.Span.End);
            edits.Add(new TextEdit(
                filePath,
                startPos.Line + 1, startPos.Character + 1,
                endPos.Line + 1, endPos.Character + 1,
                change.NewText ?? ""));
        }
    }

    /// <summary>
    /// The change to one file path. A changed file has its original text, the changes each of its
    /// documents makes against that document's own original (<see cref="PerDocument"/>), and their merge (<see cref="Merged"/>, null when
    /// the documents overlap with different text). An added file has <see cref="AddedTexts"/>, each
    /// distinct text once, and is mergeable (<see cref="Merged"/> empty) when there is one.
    /// <see cref="DocumentIds"/> are the documents the written text belongs to: every document of
    /// the file in the solution, including target frameworks whose document did not change.
    /// <see cref="SnapshotDrift"/> marks a file whose documents were loaded with different text, so
    /// the snapshot no longer agrees with itself about the file and nothing can be merged into it.
    /// </summary>
    private sealed record FileChange(
        string FilePath,
        bool IsAdded,
        SourceText? OriginalText,
        IReadOnlyList<(SourceText Original, IReadOnlyList<TextChange> Changes)> PerDocument,
        IReadOnlyList<TextChange>? Merged,
        SourceText? NewText,
        Encoding? Encoding,
        IReadOnlyList<DocumentId> DocumentIds,
        IReadOnlyList<SourceText> AddedTexts,
        bool SnapshotDrift = false);

    private static async Task<List<FileChange>> CollectFileChangesAsync(
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        var changedByPath = new Dictionary<string, List<DocumentId>>(SolutionLoader.PathComparer);
        var addedByPath = new Dictionary<string, List<DocumentId>>(SolutionLoader.PathComparer);
        var unnamed = new List<FileChange>();

        foreach (var projectChange in changedSolution.GetChanges(originalSolution).GetProjectChanges())
        {
            foreach (var id in projectChange.GetChangedDocuments())
            {
                var path = originalSolution.GetDocument(id)?.FilePath;
                if (path == null)
                {
                    unnamed.Add(await ChangedFileAsync("", [id], changedSolution, originalSolution, ct).ConfigureAwait(false));
                    continue;
                }

                if (!changedByPath.TryGetValue(path, out var ids))
                    changedByPath[path] = ids = [];
                ids.Add(id);
            }

            foreach (var id in projectChange.GetAddedDocuments())
            {
                var path = changedSolution.GetDocument(id)?.FilePath ?? "";
                if (!addedByPath.TryGetValue(path, out var ids))
                    addedByPath[path] = ids = [];
                ids.Add(id);
            }
        }

        var files = new List<FileChange>(unnamed);
        foreach (var (path, ids) in changedByPath)
            files.Add(await ChangedFileAsync(path, ids, changedSolution, originalSolution, ct).ConfigureAwait(false));

        foreach (var (path, ids) in addedByPath)
            files.Add(await AddedFileAsync(path, ids, changedSolution, ct).ConfigureAwait(false));

        return files;
    }

    /// <summary>
    /// The same file added to several target frameworks is written once. Different texts for one
    /// new path cannot both be written, which is a conflict like overlapping edits.
    /// </summary>
    private static async Task<FileChange> AddedFileAsync(
        string path, IReadOnlyList<DocumentId> ids, Solution changedSolution, CancellationToken ct)
    {
        var texts = new List<SourceText>();
        foreach (var id in ids)
        {
            var text = await changedSolution.GetDocument(id)!.GetTextAsync(ct).ConfigureAwait(false);
            var known = false;
            foreach (var seen in texts)
                known |= seen.ContentEquals(text);
            if (!known)
                texts.Add(text);
        }

        return new FileChange(
            path, IsAdded: true, OriginalText: null,
            PerDocument: [], Merged: texts.Count == 1 ? [] : null,
            texts[0], texts[0].Encoding, ids, texts);
    }

    private static async Task<FileChange> ChangedFileAsync(
        string path, IReadOnlyList<DocumentId> ids,
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        // Every id comes from a changed document of this path, so there is at least one, and a
        // changed document exists in both solutions.
        var originalText = await originalSolution.GetDocument(ids[0])!.GetTextAsync(ct).ConfigureAwait(false);
        var perDocument = new List<(SourceText Original, IReadOnlyList<TextChange> Changes)>();

        foreach (var id in ids)
        {
            var originalDoc = originalSolution.GetDocument(id)!;
            var changedDoc = changedSolution.GetDocument(id)!;

            // The changes come from the two texts and not from Document.GetTextChangesAsync, whose
            // result differs between target frameworks and between runs for the same two texts
            // (#832, #809). The merge needs equal texts to give equal changes.
            var text = await originalDoc.GetTextAsync(ct).ConfigureAwait(false);
            var changedText = await changedDoc.GetTextAsync(ct).ConfigureAwait(false);
            perDocument.Add((text, TextDiff.GetChanges(text, changedText, inPlace: ids.Count > 1)));
        }

        var documentIds = path.Length > 0 ? SolutionLoader.DocumentIdsOfFile(originalSolution, path) : ids;

        // Every document of the file, changed or not, must have been loaded with the same text.
        // If one differs, the file changed on disk between two projects' loads: that is a stale
        // snapshot, not two target frameworks competing for one span, and rebuild_solution is the
        // way out. The documents the change left alone count too, because the written text
        // reaches them.
        var drift = false;
        foreach (var id in documentIds)
        {
            var text = await originalSolution.GetDocument(id)!.GetTextAsync(ct).ConfigureAwait(false);
            drift |= !text.ContentEquals(originalText);
        }

        // Merge whole words and shorten afterwards: "Both1" and "Other" for "Both" compete for one
        // word, which the shortened insertion of "1" no longer shows.
        var merged = drift ? null : Shorten(originalText, Merge(perDocument));
        return new FileChange(
            path, IsAdded: false, originalText,
            [.. perDocument.Select(d => (d.Original, Shorten(d.Original, d.Changes)))], merged,
            merged == null ? null : originalText.WithChanges(merged),
            originalText.Encoding, documentIds, AddedTexts: [], drift);
    }

    /// <summary>
    /// Each change without the characters it keeps. Two changes that then start at one position,
    /// such as "F" and ", G" behind the same word, become one: a client that applies the edits of
    /// a preview could otherwise do so in the wrong order.
    /// </summary>
    [return: NotNullIfNotNull(nameof(changes))]
    private static List<TextChange>? Shorten(SourceText original, IReadOnlyList<TextChange>? changes)
    {
        if (changes == null)
            return null;

        var result = new List<TextChange>(changes.Count);
        foreach (var change in changes)
        {
            var shortened = TextDiff.Shorten(original, change);
            if (result.Count > 0 && result[^1].Span.Start == shortened.Span.Start)
            {
                // The earlier one is an insertion, since changes do not overlap.
                shortened = new TextChange(shortened.Span, result[^1].NewText + shortened.NewText);
                result[^1] = shortened;
                continue;
            }

            result.Add(shortened);
        }

        return result;
    }

    /// <summary>
    /// The union of every document's changes to one file, each distinct change once, in order.
    /// Null when two changes touch the same span with different results, so no one text holds both.
    /// A change both documents make, such as a call outside any <c>#if</c>, is one change.
    /// </summary>
    private static List<TextChange>? Merge(
        IReadOnlyList<(SourceText Original, IReadOnlyList<TextChange> Changes)> perDocument)
    {
        var all = perDocument.SelectMany(d => d.Changes)
            .Distinct()
            .OrderBy(c => c.Span.Start)
            .ThenBy(c => c.Span.Length)
            .ToList();

        for (var i = 1; i < all.Count; i++)
        {
            var previous = all[i - 1];
            var current = all[i];
            var overlaps = current.Span.Start < previous.Span.End
                || (current.Span.Start == previous.Span.Start && (previous.Span.IsEmpty || current.Span.IsEmpty));
            if (overlaps)
                return null;
        }

        return all;
    }

    /// <summary>
    /// Writes every changed/added document to disk as one guarded batch:
    /// <list type="number">
    /// <item>Freshness precheck (finding 1): each target's current on-disk content must still match
    /// the snapshot text the edit was computed from. Any mismatch — or a missing/unreadable file —
    /// aborts the whole batch before anything is written, returning the stale paths.</item>
    /// <item>Atomic-ish write with rollback (finding 4): texts go to a same-directory temp file
    /// first, then replace the target via <see cref="File.Move(string, string, bool)"/>; any
    /// mid-batch failure (including cancellation between files) restores every already-replaced
    /// file from bytes captured during the precheck.</item>
    /// <item>Encoding preservation (finding 8): each write uses the original document's
    /// SourceText.Encoding (falling back to the changed text's encoding, then UTF-8 without BOM),
    /// so BOM presence and charset follow what was on disk.</item>
    /// </list>
    /// </summary>
    public static async Task<SolutionWriteResult> WriteChangesToDiskAsync(
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        var (plans, staleFiles, conflictingFiles) = await BuildWritePlansAsync(
            changedSolution, originalSolution, ct).ConfigureAwait(false);

        if (staleFiles.Count > 0 || conflictingFiles.Count > 0)
            return new SolutionWriteResult(false, staleFiles, [], conflictingFiles);

        WriteAllWithRollback(plans, ct);

        var written = new List<WrittenDocument>();
        foreach (var plan in plans)
        {
            foreach (var id in plan.DocumentIds)
                written.Add(new WrittenDocument(id, plan.NewText));
        }

        return new SolutionWriteResult(true, [], written, []);
    }

    /// <summary>One pending file write: target path, the documents that share it (one per target
    /// framework of a multi-targeted project), new content, encoding to write with, and the
    /// pre-write on-disk bytes for rollback (null for added documents that had no file).
    /// Internal (with <see cref="WriteAllWithRollback"/>) so tests can exercise the rollback
    /// path deterministically — after the freshness precheck, a mid-batch failure is only
    /// reachable through platform-dependent races at the public API level.</summary>
    internal sealed record WritePlan(
        string FilePath, IReadOnlyList<DocumentId> DocumentIds, SourceText NewText,
        Encoding Encoding, byte[]? OriginalBytes);

    private static async Task<(List<WritePlan> Plans, List<string> StaleFiles, List<string> ConflictingFiles)> BuildWritePlansAsync(
        Solution changedSolution, Solution originalSolution, CancellationToken ct)
    {
        var plans = new List<WritePlan>();
        var staleFiles = new List<string>();
        var conflictingFiles = new List<string>();
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // One plan per file, not per document: a multi-targeted file is a document in each target
        // framework, and writing those one after another kept only the last one's edits (#752).
        foreach (var file in await CollectFileChangesAsync(changedSolution, originalSolution, ct).ConfigureAwait(false))
        {
            if (file.FilePath.Length == 0)
                continue;

            if (file.SnapshotDrift)
            {
                staleFiles.Add(file.FilePath);
                continue;
            }

            if (file.Merged == null)
            {
                conflictingFiles.Add(file.FilePath);
                continue;
            }

            if (file.IsAdded)
            {
                // An added document has no snapshot original: any file already at its path is
                // content the snapshot doesn't know about, so writing would clobber it — stale.
                if (File.Exists(file.FilePath))
                {
                    staleFiles.Add(file.FilePath);
                    continue;
                }

                plans.Add(new WritePlan(
                    file.FilePath, file.DocumentIds, file.NewText!, file.Encoding ?? utf8, OriginalBytes: null));
                continue;
            }

            // Read the current bytes once: they serve both the freshness comparison and,
            // if the batch later fails, a byte-exact rollback restore.
            var currentBytes = await TryReadAllBytesAsync(file.FilePath, ct).ConfigureAwait(false);
            if (currentBytes == null || !MatchesSnapshot(currentBytes, file.OriginalText!))
            {
                staleFiles.Add(file.FilePath);
                continue;
            }

            plans.Add(new WritePlan(
                file.FilePath, file.DocumentIds, file.NewText!,
                file.Encoding ?? file.NewText!.Encoding ?? utf8,
                currentBytes));
        }

        return (plans, staleFiles, conflictingFiles);
    }

    /// <summary>
    /// Freshness comparison semantics: the snapshot text was itself loaded from this file
    /// (MSBuildWorkspace's file loader and the incremental rebuild both use
    /// SourceText.From(stream), which preserves line endings exactly), so an ordinal
    /// comparison would normally suffice. Newlines are still normalized on both sides first
    /// so that a line-ending-only divergence (a git autocrlf checkout or an editor EOL
    /// conversion between load and apply — plausible on Windows) doesn't spuriously veto
    /// every write: EOL drift alone is not the "someone edited this file" conflict this
    /// check exists to catch, and overwriting it with snapshot-derived text is acceptable.
    /// </summary>
    private static bool MatchesSnapshot(byte[] currentBytes, SourceText snapshotText)
    {
        using var reader = new StreamReader(
            new MemoryStream(currentBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var diskText = reader.ReadToEnd();
        return string.Equals(
            NormalizeNewlines(diskText),
            NormalizeNewlines(snapshotText.ToString()),
            StringComparison.Ordinal);
    }

    private static string NormalizeNewlines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal)
               .Replace("\r", "\n", StringComparison.Ordinal);

    private static async Task<byte[]?> TryReadAllBytesAsync(string path, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Missing (FileNotFound/DirectoryNotFound) or unreadable: freshness cannot be
            // verified, so the file counts as stale and the batch aborts untouched.
            return null;
        }
    }

    /// <summary>
    /// Atomic-ish batch write: each text is written to a temp file in the target's directory,
    /// then moved over the target (a same-volume rename, so a crash cannot leave a half-written
    /// target). On any mid-batch failure — including cancellation between files — every
    /// already-replaced target is restored from its precheck-captured bytes and the temp file is
    /// deleted, so the batch either fully applies or leaves the tree as it was. Cancellation
    /// DURING a temp-file write is harmless for that file: its target hasn't been touched yet.
    /// </summary>
    internal static void WriteAllWithRollback(List<WritePlan> plans, CancellationToken ct)
    {
        var replaced = new List<WritePlan>();
        string? tempPath = null;
        string? failedFile = null;
        try
        {
            foreach (var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                failedFile = plan.FilePath;

                var dir = Path.GetDirectoryName(plan.FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                tempPath = plan.FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var writer = new StreamWriter(tempPath, append: false, plan.Encoding))
                    plan.NewText.Write(writer, ct);

                File.Move(tempPath, plan.FilePath, overwrite: true);
                tempPath = null;
                replaced.Add(plan);
            }
        }
        catch (Exception ex)
        {
            var rollbackFailures = RollBack(replaced, tempPath);
            var rollbackNote = rollbackFailures.Count == 0
                ? $"All {replaced.Count} previously written file(s) were rolled back; no changes remain on disk."
                : $"ROLLBACK INCOMPLETE — these files could not be restored: {string.Join(", ", rollbackFailures)}.";

            if (ex is OperationCanceledException)
            {
                throw new OperationCanceledException(
                    $"Write batch cancelled at '{failedFile}'. {rollbackNote}", ex, ct);
            }

            throw new IOException(
                $"Failed writing '{failedFile}': {ex.Message} {rollbackNote}", ex);
        }
    }

    /// <summary>Best-effort restore of already-replaced targets (and removal of a leftover temp
    /// file). Returns the paths that could not be restored; never throws.</summary>
    private static List<string> RollBack(List<WritePlan> replaced, string? tempPath)
    {
        var failures = new List<string>();

        if (tempPath != null)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (IOException) { failures.Add(tempPath); }
            catch (UnauthorizedAccessException) { failures.Add(tempPath); }
        }

        foreach (var plan in replaced)
        {
            try
            {
                if (plan.OriginalBytes != null)
                    File.WriteAllBytes(plan.FilePath, plan.OriginalBytes);
                else
                    File.Delete(plan.FilePath);   // added document — nothing existed before
            }
            catch (IOException) { failures.Add(plan.FilePath); }
            catch (UnauthorizedAccessException) { failures.Add(plan.FilePath); }
        }

        return failures;
    }
}
