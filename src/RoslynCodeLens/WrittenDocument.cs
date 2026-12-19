using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens;

/// <summary>
/// One document a write reached: <see cref="Text"/> is what was written to its file and
/// <see cref="OriginalVersion"/> the text version of the snapshot document the write was computed
/// from (null for a document the write added). The commit applies <see cref="Text"/> only while
/// the snapshot document still has that version. Every refresh from disk gives the document a new
/// version, even when the file was saved back to the same text, so a different version means the
/// snapshot already reflects a read after the write and <see cref="Text"/> would overwrite it (#764).
/// </summary>
public sealed record WrittenDocument(DocumentId Id, VersionStamp? OriginalVersion, SourceText Text);
