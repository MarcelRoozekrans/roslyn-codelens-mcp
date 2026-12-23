using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens;

/// <summary>
/// One document a write reached: <see cref="Text"/> is what was written to its file. The commit
/// applies it only while the file still holds it (#764).
/// </summary>
public sealed record WrittenDocument(DocumentId Id, SourceText Text);
