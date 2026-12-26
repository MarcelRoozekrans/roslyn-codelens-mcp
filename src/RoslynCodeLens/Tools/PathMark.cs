using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

// A node on a path from a disposable value's origin, and what it does to the places that hold
// the value, see PlaceMap. `Place` is the place a Set or Clear writes, 0 being the origin local.
// `From` and `Requires` are masks over place indexes, so place 1 is mask 2:
//
//   var t = s;        Set,  Place 1, From 1      t holds the value exactly when s does
//   s = Other();      Clear, Place 0             s no longer holds it
//   t.Dispose();      FullRelease, Requires 2    releases it when t holds it
//   s = new X(s);     Set, Place 0, From 1, Wrapped: true   s now holds a wrapper of it
//
// A container that loses the value, `Array.Clear(items)`, is a Clear of its object place, so a
// release through it stops counting on the paths through the clear.
//
// A Set with `Joins` adds to the Set before it at the same node instead of replacing it: the
// place holds the value when any of the fills does, as `pair` in `var pair = (s, t);` holds it
// through either element.
//
// A Clear with `Through` takes effect only while that reference of ReferenceChange stands:
// `items[0] = null` empties an array only while `items` still refers to it. A Refer mark carries
// `References` and changes no place.
internal readonly record struct PathMark(
    SyntaxNode Node, PathMarkKind Kind, int Place = 0, ulong From = 0, ulong Requires = 1, bool Wrapped = false, bool Joins = false,
    ulong Through = 0, ReferenceChange? References = null);
