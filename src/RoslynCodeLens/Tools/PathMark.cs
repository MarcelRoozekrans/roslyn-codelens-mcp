using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

// A node on a path from a disposable local's declaration, and what it does to the value.
internal readonly record struct PathMark(SyntaxNode Node, PathMarkKind Kind);
