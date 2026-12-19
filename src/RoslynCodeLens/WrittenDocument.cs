using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens;

/// <summary>
/// One document a write reached: <see cref="Text"/> is what was written to its file and
/// <see cref="Original"/> the snapshot text the write was computed from (null for a document the
/// write added). The commit applies <see cref="Text"/> only while the snapshot still holds
/// <see cref="Original"/>: any other text means the snapshot was refreshed from disk after the
/// write, and putting <see cref="Text"/> back would overwrite something newer (#764).
/// </summary>
public sealed record WrittenDocument(DocumentId Id, SourceText? Original, SourceText Text);
