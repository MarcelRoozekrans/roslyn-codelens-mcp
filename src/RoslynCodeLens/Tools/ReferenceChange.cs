namespace RoslynCodeLens.Tools;

// What a node does to the references, "this local or object may refer to that object", that hold
// on a path, one bit each: `Drops` end there and `Gives` begin, and each copy makes `To` stand
// when `From` stood before the node, as `view = items` makes `view` refer to what `items` did.
internal sealed record ReferenceChange(ulong Drops, ulong Gives, IReadOnlyList<(ulong From, ulong To)> Copies);
