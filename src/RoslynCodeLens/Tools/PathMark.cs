using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

// A node on a path from a disposable value's origin, and what it does to the places that hold
// the value, see PlaceMap. `Place` is the place a Set or Clear writes, 0 being the origin local.
// `From`, `Requires` and `Groups` are masks over place indexes, so place 1 is mask 2:
//
//   var t = s;        Set,  Place 1, From 1      t holds the value exactly when s does
//   s = Other();      Clear, Place 0             s no longer holds it
//   t.Dispose();      FullRelease, Requires 2    releases it when t holds it
//   s = new X(s);     Set, Place 0, From 1, Wrapped: true   s now holds a wrapper of it
//
// `Groups` has a bit for each container a release was folded in through, as in
// `var items = new[] { s }; _items = items;`, so that a Drop from that container stops the
// release from counting on the paths through the drop.
internal readonly record struct PathMark(
    SyntaxNode Node, PathMarkKind Kind, int Place = 0, ulong From = 0, ulong Requires = 1, bool Wrapped = false, ulong Groups = 0);
