using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

// A node on a path from a disposable local's declaration, and what it does to the value.
// `Groups` has a bit for each container the mark was folded in through, as in
// `var items = new[] { s }; _items = items;`, so that a drop of the value from that container
// stops the mark from counting on the paths through the drop.
internal readonly record struct PathMark(SyntaxNode Node, PathMarkKind Kind, ulong Groups = 0);
