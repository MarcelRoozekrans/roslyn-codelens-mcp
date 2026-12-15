# find_disposable_misuse holder set (#690) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make `find_disposable_misuse`'s every-path search track, per path, which places (locals and containers) hold the created value, so the ten shapes in #690 stop giving false Warnings and shape 4 gives its `OwnershipTransferred` Info.

**Architecture:** `HandOffPaths.Search` replaces its one-local `Content`/`Dropped` state with three `ulong` masks over places (`Held`, `Wrapped`, `KnownNull`) and handles `Set`/`Clear`/release events. `OwnershipAnalysis.MarksOf` stops folding other locals' marks (`Folded`) and instead discovers places and emits one event per reference of every place, wherever it is in source order. Routing sends loop-written locals to the graph.

**Tech Stack:** C# / .NET, Roslyn `ControlFlowGraph` and `IOperation`, xUnit 2.

**Spec:** `docs/plans/2026-12-15-disposable-holder-set-design.md` (approved 2026-12-15). Plan approved 2026-12-15, execution: native (inline, superpowers:executing-plans), then one whole-branch review. Read it before any task: the event table, the container rules and the origin-rerun rule are not repeated here.

## Global Constraints

- **A missed leak is worse than a false warning.** Where the model cannot tell whether a place holds the value, take the answer that reports, or hand the local to the source order. Never the answer that hides a leak.
- The existing suites must pass **without edits to their expectations**: `FindDisposableMisusePathTests`, `…OwnershipTests`, `…FlowTests`, `…FluentTests`, `…TaskTests`, `…TypeParameterTests`, `…ToolTests`, `GetProjectHealthDisposableInfoTests`. If one has to change, stop and raise it with the operator. The one approved exception is `ReturnedThenWrappedInItselfAndReturned`, see Task 3, Step 1.
- `HandOffPathsTests` builds marks by hand. Translating its marks to the new kinds is allowed. Changing its expected outcomes is not.
- `HandOffPaths.DefaultBudget` stays at 100 000. One `HandOffPaths` per method body.
- At most 64 places. With more, or with a place that `IsWrittenOutOfOrder` rejects, the source order decides for the whole local.
- Comment style: each rule is explained above the member that implements it, with a code example. Keep `Known limit:` comments in tests true.
- Test runs: one test project at a time, with a filter. Never two `dotnet test` runs at once. The standard filter is
  `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~FindDisposableMisuse|FullyQualifiedName~HandOffPaths|FullyQualifiedName~GetProjectHealthDisposableInfo"`, called **the disposable filter** below.
- Commit messages: conventional commits, no nested parentheses in the body, no Claude trailer.

## Review Focus

1. **One container local, two creation sites.** `var items = new[] { s }; if (k) items = new[] { other }; _items = items;` must still be reported: the second write is a `Clear` of `items`' local place. Test: `ArrayLocalReplacedOnOneBranch` in Task 3.
2. **A stale reference that drops after a refill.** With the approved conservative rule, a visible change through a local that once referenced the object clears it, even after the creation ran again. Test: `StaleReferenceClearedAfterRefill` in Task 3, reported.
3. **More than 64 places.** The source order decides, with no exception or budget blow-up. Test: `SixtyFiveCopies_SourceOrderDecides` in Task 3.
4. **A value held only by an object place.** An array that still holds the value but that no local refers to does not reach it, so a throw follows the handlers and a reentry of the origin loses it. Test: `ObjectPlaceAloneDoesNotReach` in Task 2.
5. **A holder that came through a call or a user-defined conversion.** It counts for releases, but a null test of it takes both edges. The existing `ConvertedStoredUnderNullTest` and `CallResultInLocalStored` cover this. Task 3 keeps such locals out of `PlaceMap.LocalPlaces`.

---

### Task 1: Delegates run at once release the value (shape 5)

**Files:**
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs` (`IsReleasedByDelegate`, around line 1582)
- Create: `tests/RoslynCodeLens.Tests/Tools/FindDisposableMisuseHolderTests.cs`
- Modify: `README.md:63`, `plugins/roslyn-codelens/skills/roslyn-codelens/SKILL.md:247`

**Interfaces:**
- Produces: `FindDisposableMisuseHolderTests` with the same harness as `FindDisposableMisusePathTests` (`Source` const, `Analysis` lazy, `Load`, `WithoutTestFrameworks`, `SourceCompiles`, `HitsIn`, and theories `Released_IsNotReported(string method)` and `Kept_IsReportedAsNotDisposed(string method, string snippet)`). Task 3 adds `Transferred_IsReportedAsInfo(string method, string snippet)` with its first row, because an xUnit theory without rows fails. Later tasks add methods to `Source` and rows to these theories. Namespace in the source is `Holders`, class `Cases`.
- Produces: `private static RunNow RunsNow(IDelegateCreationOperation creation)` with `private enum RunNow { No, BeforeReturn, Later }`.

- [ ] **Step 1: Write the failing tests.** Create the test class. Put these methods in `Source`; each holds `var s = new MemoryStream();` first:
  - `StoredOrDisposedByTaskRun(bool k)`: `if (k) _stream = s; else Task.Run(() => s.Dispose());`
  - `StoredOrDisposedByListForEach(bool k, List<int> xs)`: `if (k) _stream = s; else xs.ForEach(_ => s.Dispose());`
  - `StoredOrDisposedByArrayForEach(bool k, int[] xs)`: `else Array.ForEach(xs, _ => s.Dispose());`
  - `StoredOrDisposedByParallelInvokeGroup(bool k)`: `else Parallel.Invoke(s.Dispose);`
  - `DisposedByForEachThenCleared(List<int> xs)`: `xs.ForEach(_ => s.Dispose()); s = null!;`
  - Control `StoredOrDisposedByTaskRunThenCleared(bool k)`: `if (k) _stream = s; else Task.Run(() => s.Dispose()); s = null!;`
  - Control `StoredOrDisposedByInvokedLocalDelegate(bool k)`: `if (k) _stream = s; else { Action a = () => s.Dispose(); a(); }`

  Rows: the first five in `Released_IsNotReported`, the two controls in `Kept_IsReportedAsNotDisposed` with snippet `"s = new MemoryStream()"`.

- [ ] **Step 2: Run them and see them fail.** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~FindDisposableMisuseHolderTests"`. Expected: the five released rows FAIL with one Warning each. Both controls and `SourceCompiles` PASS.

- [ ] **Step 3: Implement `RunsNow` and use it in `IsReleasedByDelegate`.** `BeforeReturn` when the creation is the argument of `System.Collections.Generic.List<T>.ForEach`, `System.Array.ForEach`, or any method of `System.Threading.Tasks.Parallel`. `Later` for `System.Threading.Tasks.Task.Run`. `No` otherwise. Match on the containing type's full metadata name, not the method name alone. In `IsReleasedByDelegate`, the final condition becomes: `BeforeReturn`, or (`Later` or `IsOwned(creation)`) with no write to the local after `start`. Update the comment above `IsReleasedByDelegate`, with an example of each API kind.

- [ ] **Step 4: Run the tests.** The same filter. Expected: all PASS. Then run the disposable filter. Expected: all PASS, with no expectation edits.

- [ ] **Step 5: Update the docs.** In README.md and SKILL.md, the sentence about a lambda or `Dispose` method group that releases when the delegate is returned or stored gets: one passed straight to `List<T>.ForEach`, `Array.ForEach` or a `Parallel` method releases at the call, and one passed to `Task.Run` too when the local is not written again.

- [ ] **Step 6: Commit.** `feat: count delegates run at once as a release` with a body that names #690 shape 5.

---

### Task 2: Holder masks in the path search

The search learns places, `Set`, `Clear`, requires masks and the origin-rerun rule. `OwnershipAnalysis` still emits place-0 marks, folded marks and drop groups, so the tool's output does not change. The new abilities are proven through `HandOffPathsTests`.

**Files:**
- Modify: `src/RoslynCodeLens/Tools/PathMark.cs`, `src/RoslynCodeLens/Tools/PathMarkKind.cs`, `src/RoslynCodeLens/Tools/HandOffPaths.cs`
- Create: `src/RoslynCodeLens/Tools/PlaceMap.cs`
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs` (only where `MarksOf` builds `Write`/`SelfWrap` marks, line 1078, and `Folded`'s `SelfWrap` filter, line 1211)
- Test: `tests/RoslynCodeLens.Tests/Tools/HandOffPathsTests.cs`

**Interfaces:**
- Produces, used by Task 3:
  ```csharp
  internal readonly record struct PathMark(
      SyntaxNode Node, PathMarkKind Kind, int Place = 0, ulong From = 0, ulong Requires = 1, bool Wrapped = false, ulong Groups = 0);
  internal enum PathMarkKind { FullRelease, WrapperHandOff, Set, Clear, Drop }

  // Which locals are places a null test can read, and what each local place needs to reach the value.
  internal sealed record PlaceMap(IReadOnlyDictionary<ILocalSymbol, ulong> LocalPlaces, IReadOnlyList<ulong> Reaches)
  {
      public static PlaceMap Single(ILocalSymbol local);   // { local: 1 }, [1]
  }

  public PathOutcome? WorstPath(
      ILocalSymbol local, SyntaxNode start, IReadOnlyList<PathMark> marks,
      IReadOnlyCollection<ILocalSymbol>? aliases = null, PlaceMap? places = null);
  ```
  `Place` is a place index (0 to 63). `From`, `Requires` and the `PlaceMap` values are masks over place indexes, so place 1 is mask 2. Below, `Set(1, From 1)` means: set place 1 from the places in mask 1, which is place 0. `From` must not be 0 for a `Set`. `Requires` is used by the two release kinds.
- Search semantics, pinned by the spec's event table:
  - State `(Held, Wrapped, KnownNull, Dropped)` replaces `Holding`. The start is `Held = 1`.
  - The value **reaches** the path when some `r` in `places.Reaches` has `(r & ~Held) == 0`. This replaces `Content == Original` in the throw rules of `BranchEnds` and `FinallyEnds`.
  - Reaching the origin again: apply the marks before `origin.Index`, then `Clear(0)`, which also clears bit 0 of `Wrapped` and `KnownNull` and keeps `transferred`. Lost when the value no longer reaches; otherwise go on with the marks after `origin.Index` and out of the block.
  - A release counts when `(Requires & ~Held) == 0` and `(Groups & Dropped) == 0`. `FullRelease` with `(Requires & Wrapped) == 0` ends the path as released. Otherwise the release sets `transferred`.
  - Null tests: for a tested local with mask `m` in `LocalPlaces`, `(Held & m) != 0` takes only the non-null edge, and `(KnownNull & m) == m` takes only the null edge. A local in `aliases` takes only the non-null edge while bit 0 is held, as today. Anything else takes both edges. A flow capture counts only when every captured value gives the same answer.
  - A `Clear` whose node is a simple assignment of a `null` or `default` constant to a local sets the place's `KnownNull` bit. That is `IsNullWrite`, narrowed to a local target.

- [ ] **Step 1: Translate the existing `HandOffPathsTests` marks.** `PathMarkKind.Write` becomes `Clear` (place 0), and `SelfWrap` becomes `Set` with `Place: 0, From: 1`. `Drop` and `Groups` stay. No expected outcome changes.

- [ ] **Step 2: Write the failing tests.** Add methods to `HandOffPathsTests.Source` and facts that pass hand-built marks and a `PlaceMap`:
  - `Rotate(int n)`: `var s = Make(); for (var i = 0; i < n; i++) { var p = s; s = Other(); p.Dispose(); } _f = s;`. Marks: `Set(1, From 1)` at `p = s`, `Clear(0)` at `s = Other()`, `FullRelease Requires 2` at `p.Dispose()`, `FullRelease Requires 1` at `_f = s`. Places `{s:1, p:2}`, reaches `[1, 2]`. Fact `HolderRotation_IsReleased`: Released. Fact `HolderRotationWithoutDispose_IsLeaked`, without the `p.Dispose()` mark: Leaked.
  - `DeclaredInLoopKeptByCopy(int n)`: `Stream? keep = null; for (var i = 0; i < n; i++) { var s = Make(); keep?.Dispose(); keep = s; } keep?.Dispose();`. Marks: `FullRelease Requires 2` at both `keep?.Dispose()`, `Set(1, From 1)` at `keep = s`. Fact `OriginReenteredWhileCopyHolds_GoesOn`: Released. Fact `OriginReenteredAfterCopyDropped_IsLeaked`, without the in-loop dispose mark: Leaked.
  - `StoredOrWrappedThenStored(bool k)`: `Stream s = Make(); if (k) { _f = s; return; } s = new BufferedStream(s); _g = s;`. Marks: releases at `_f = s` and `_g = s`, and `Set(0, From 1, Wrapped)` at `s = new BufferedStream(s)`. Fact `ReleaseThroughWrappedPlace_IsTransferred`: Transferred.
  - `ClearedWhileCopyHoldsThenCaughtThrow(bool k)`: `var s = Make(); var t = s; s = null!; try { if (k) throw new InvalidOperationException(); } catch (InvalidOperationException) { return; } _f = t;`. Marks: `Set(1, From 1)` at `t = s`, `Clear(0)` at `s = null!`, `FullRelease Requires 2` at `_f = t`. Fact `ThrowWhileCopyHolds_HasNoOutcome`: Released. Fact `ThrowAfterEveryHolderCleared_FollowsCatch`, with an extra `Clear(1)` at a `t = null!;` placed before the `try`: Leaked.
  - Review Focus 4, `ArrayKeptAfterLocalsCleared(bool k)`: `var s = Make(); var items = new[] { s }; s = null!; items = null!; try { if (k) throw new InvalidOperationException(); } catch (InvalidOperationException) { return; } _items = items;` (add `private Stream[]? _items;`). Place indexes: 0 is `s` (mask 1), 1 is the array object (mask 2), 2 is `items` (mask 4, requires 6). Marks: `Set(1, From 1)` at `new[] { s }`, `Set(2, From 2)` at `items = new[] { s }`, `Clear(0)` at `s = null!`, `Clear(2)` at `items = null!`, `FullRelease Requires 6` at `_items = items`. Places `{s:1, items:4}`, reaches `[1, 6]`. Fact `ObjectPlaceAloneDoesNotReach`, with the store mark changed to `Requires 2` so that the path without the throw releases, and only the throw rule can make it Leaked: only the object holds the value, so the throw follows the catch, Leaked. A search that took `Held != 0` as reaching would give Released. Fact `ObjectPlaceWithItsLocal_Reaches`, without the `Clear(2)` mark: the throw has no outcome and the store releases, Released.

- [ ] **Step 3: Run them and see them fail.** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~HandOffPathsTests"`. Expected: the new facts fail to compile until the types exist, then FAIL on outcome.

- [ ] **Step 4: Implement the masks in `HandOffPaths`, then `PathMark`, `PathMarkKind` and `PlaceMap`.** Thread the new state through `Walk`, `BranchEnds`, `ThroughFinallies`, `FinallyEnds`, `ThrowInFinally` and the `visited` sets, and key the `_finallyEnds` cache on it. The position rule in `WorstPath` becomes: `Set`, `Clear` and `Drop` take effect at `Node.Span.End`, releases at `Node.SpanStart`. In `MarksOf`, a write becomes `Clear` and a self-wrap becomes `Set(0, From 1, Wrapped: false)`: `Wrapped` stays false here so that `Classify`'s `IsWrappedInItselfBefore` still decides, and the output does not change. Rewrite the comments of `PathMark`, `PathMarkKind`, `Search`, `Walk` and `BranchesTaken` for the new state.

- [ ] **Step 5: Run the tests.** The `HandOffPathsTests` filter, then the disposable filter. Expected: all PASS, with no expectation edits.

- [ ] **Step 6: Commit.** `refactor: track holder masks over places in the path search`.

---

### Task 3: Places replace the folded marks (shapes 1 to 4 and 6 to 9)

**Files:**
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs`: make the class `static partial`, and `OwnershipAnalysis` `sealed partial`. Change `Classify`, `PathOutcomeFrom`, `LocalMarks`, `MarksOf`, `AddMarks` and `LocalTarget`. Delete `Folded`, `FirstReplacingWrite`, `ReplacingWriteAfter`, `SplitsInSourceOrder` with `OwnNodesOf` and `GotoTargetStart` when nothing else uses them, `_groups`, `_folding`, and the alias list of `IsCopyOf`.
- Create: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.Places.cs`, which holds place discovery and event building.
- Modify: `PathMark.cs` and `PathMarkKind.cs` (remove `Drop` and `Groups`), and `HandOffPaths.cs` (remove `Dropped` and the `aliases` parameter).
- Test: `FindDisposableMisuseHolderTests.cs`, `HandOffPathsTests.cs` (translate the drop and alias facts), `FindDisposableMisusePathTests.cs` (see Step 1).
- Modify: `README.md:63` and `SKILL.md:247`. Add one sentence: values that move between locals, loop passes, tuples, arrays and collections in the method are followed per path.

**Interfaces:**
- Consumes: Task 2's `PathMark`, `PlaceMap`, `WorstPath` (in Task 3 it no longer takes `aliases`).
- Produces:
  ```csharp
  private readonly record struct LocalMarks(List<PathMark> Marks, bool HasHandOff, PlaceMap Places);
  private LocalMarks? MarksOf(ILocalSymbol local, SyntaxNode start);   // null: the source order decides
  private readonly record struct LocalTarget(
      ILocalSymbol Local, SyntaxNode Start, bool Wrapped, bool Contained = false, IOperation? Container = null, bool ThroughCall = false);
  ```
  `Container` is the innermost array, collection or tuple creation on the way. `ThroughCall` is set when a call result or a user-defined conversion was on the way.
- Place discovery, in `Places.cs`. Pinned decisions; the spec's Places and Events sections are the rules:
  - Place 0 is the origin local. A **local place** is keyed by the local for copies, wrappers and tuples, and by `(local, object place)` for a local that references an array or collection. An **object place** is keyed by its creation `IOperation`.
  - Each place has a `Requires` mask: itself, plus the object places of the place it was filled from, plus its own object for a local place of a reference container. In `outer = new[] { items }`, a release through `outer` requires `{outer, O_outer, O_items}`, and `items[0] = null` clears `O_items`.
  - Each discovered fill is `Set(place, From = Requires(source place), Wrapped = target.Wrapped)` at `target.Start`, or at `Container.Syntax` for an object place. A self-target, as in `s = new BufferedStream(s)` or `s = Keep(s)`, is a `Set` of the same place, wrapped only through a constructor.
  - A second run of a creation site: the object's `Set`, then a `Clear` of every other local place bound to that object, all at the creation node and in that order, then the assigned local's `Set` at its assignment.
  - Every write to a place local that is not the start of one of its `Set`s is a `Clear` of each of that local's places. Each `VisibleChangeAt` reference clears every object place that the local is ever bound to, and for a tuple its own place.
  - A target is not a place, and its feeding reference is judged as today by `AddMarks`, when it is in another function or a using local, when an arm is on the way, or when the container has a visible change in a lambda or local function. More than 64 places, or a place local that `IsWrittenOutOfOrder` rejects, makes `MarksOf` return null.
  - Release marks get `Requires = Requires(place read)`. `HasHandOff` is set by any release that is not a disposal in its home, by a `WrapperHandOff`, and by any release through a place first reached through a constructor from another place. A self-wrap does not set it.
  - `PlaceMap.LocalPlaces` holds place 0 and the locals whose every `Set` is a direct copy (identity or reference conversion, no call, no constructor, no container). That is the conversion rule of `IsCopyOf`. `Reaches` holds `Requires` of every local place.
  - Every reference of every place becomes an event, wherever it is in source order. The `position <= start` skip, the `IsOnBackEdgeOfWrite` skip and `IsInDroppingWriteOfItself` go away from `MarksOf`. All three stay in `ClassifyInSourceOrder` and `IsDisposedOnEveryPathFrom`.
- `Classify`: `(PathOutcome.Released, _) => Ownership.Released`, with no `IsWrappedInItselfBefore` check. That method stays for `ClassifyInSourceOrder` only.

- [ ] **Step 1: Raise the shape-4 conflict before writing code.** `FindDisposableMisusePathTests.ReturnedThenWrappedInItselfAndReturned` is shape 4's exact code, listed under `Released_IsNotReported`, while the approved spec wants `OwnershipTransferred` Info for it. The operator ruled on 2026-12-15 that shape 4 wins. Move that row from `Released_IsNotReported` to a new `[InlineData]` of a transferred theory in that class, and update the comment above the method. Do not touch any other expectation.

- [ ] **Step 2: Write the failing tests.** Add to `FindDisposableMisuseHolderTests.Source`, with each code taken from the spec's Goals table or #690. Shapes not reported, in `Released_IsNotReported`:
  - `RotatedThenStored(int n)` (1), `RetriedUntilStored()` (2, with `private static bool Init(Stream s)`), `CopyClearedOnDisposingBranch(bool k)` (3), `AliasStoredPastBypassedWrite(bool k, Stream other)` (6), `NestedArrayStoredThenCleared(bool j, bool keep)` (7, with `private Stream[]?[]? _outer;`), `TupleCopyStoredAfterOriginalCleared()` (8, with `private (Stream?, int) _pair;`), `ArrayRefilledInLaterPass()` (9, with `private static bool Retry()`).

  Shape 4, in `Transferred_IsReportedAsInfo` with snippet `"s = new MemoryStream()"`: `ReturnedOrWrappedInItselfAndReturned(bool k)`.

  Controls, in `Kept_IsReportedAsNotDisposed` with snippet `"current = new MemoryStream()"` for the rotations and `"s = new MemoryStream()"` otherwise:
  - `RotatedWithoutDisposeThenStored(int n)`, `RetriedWithoutDispose()`, `CopyClearedWithoutDispose(bool k)`, `AliasBypassWithoutDispose(bool k, Stream other)`, `NestedArrayClearedWithoutDispose(bool j, bool keep)`
  - `TupleClearedBeforeCopy()`: `pair.Item1 = null; var copy = pair; _pair = copy;`
  - `ArrayClearedThenStoredInSamePass()`: `for (;;) { var items = new[] { s }; Array.Clear(items); _items = items; break; }`
  - `ArrayClearedThroughOtherReference(bool keep)`: `var items = new Stream?[] { s }; var view = items; view[0] = null; if (keep) _items = items; else s.Dispose();`
  - Review Focus 1, `ArrayLocalReplacedOnOneBranch(bool k, Stream other)`: `var items = new[] { s }; if (k) items = new[] { other }; _items = items;`
  - Review Focus 2, `StaleReferenceClearedAfterRefill()`: `Stream[]? last = null; for (;;) { var items = new[] { s }; if (Retry()) { last = items; continue; } if (last != null) Array.Clear(last); _items = items; break; }`

  Review Focus 3, `SixtyFiveCopies_SourceOrderDecides`: a separate fact over a generated method in which `s` is copied through 65 locals (`var t1 = s; var t2 = t1; …`) and the last copy is stored. Assert that no exception is thrown and the hit list is empty, since the source order follows the chain through `IsOwned`.

- [ ] **Step 3: Run them and see them fail.** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~FindDisposableMisuseHolderTests"`. Expected: shapes 1 to 4 and 6 to 9 FAIL. Write down which controls already pass, because the implementation must keep them passing.

- [ ] **Step 4: Implement place discovery and the events** in `Places.cs`, then rewire `MarksOf`, `AddMarks`, `PathOutcomeFrom` and `Classify`. Remove `Drop`, `Groups`, `Dropped` and `aliases`. Translate `HandOffPathsTests`' drop facts to `Clear` marks on object places (the `ManyDropsOutcome` budget fact keeps its 12 independent places and its expectations), and its alias facts to `Set` marks with a `PlaceMap`. Delete the dead members listed under Files. Write the comment above each new member with a code example. Update the comment above `MarksOf` that explains why back-edge references were skipped.

- [ ] **Step 5: Run the tests.** The holder filter, then the disposable filter. Expected: all PASS. Any other expectation that changes is a finding: stop and raise it, do not adjust it.

- [ ] **Step 6: Update README.md and SKILL.md** (see Files) and the `Known limit:` comments that the change lifts. `grep -n "Known limit" tests/RoslynCodeLens.Tests/Tools/FindDisposableMisuse*Tests.cs` lists them.

- [ ] **Step 7: Commit.** `fix: follow disposables across copies, loop passes and containers per path`. The body names #690 shapes 1 to 4 and 6 to 9.

---

### Task 4: Route loop-written locals to the graph (shape 10), and check the cost

**Files:**
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs`: `PathOutcomeFrom`, `IsDisposedOnEveryPathFrom`, and `IsOnBackEdgeOfWrite` (rename it, see Step 3)
- Test: `FindDisposableMisuseHolderTests.cs`

**Interfaces:**
- Consumes: Task 3's `MarksOf` and `LocalMarks`.
- Produces: `private bool IsReadOnLaterPass(ILocalSymbol local, SyntaxNode start)`. It is true when a reference of the local after `start` sits in a loop that writes the local and does not contain `start`, which is today's `IsOnBackEdgeOfWrite` test over the local's references.

- [ ] **Step 1: Write the tests.** Add `RotatedThenDisposed(int n)`: `var current = new MemoryStream(); for (var i = 0; i < n; i++) { var previous = current; current = new MemoryStream(); previous.Dispose(); } current.Dispose();`, as a `Released_IsNotReported` row. Add the control `RotatedWithoutDisposeThenDisposed(int n)`, the same without `previous.Dispose();`, as a `Kept` row with snippet `"current = new MemoryStream()"`.

- [ ] **Step 2: Confirm what happens today.** Run the holder filter. Expected: `RotatedThenDisposed` FAILS with a Warning, which the spec expects but has not confirmed. If it passes, tell the operator that shape 10 already works, keep the tests, and skip Step 3.

- [ ] **Step 3: Implement the routing.** `PathOutcomeFrom` asks the graph when `marks.HasHandOff || IsReadOnLaterPass(local, start)`. `IsDisposedOnEveryPathFrom` returns false at once when `IsReadOnLaterPass` holds. `ClassifyInSourceOrder` stays the fallback and keeps its own back-edge rule. Rename `IsOnBackEdgeOfWrite` to `IsInLoopWritingLocal`, since routing is now its only graph-side use, and update its comment and callers.

- [ ] **Step 4: Run the tests.** The holder filter, then the disposable filter. Expected: all PASS, with no expectation edits.

- [ ] **Step 5: Check the cost.** Run the benchmark on `origin/main` in a temporary worktree and on this branch, one after the other:
  `dotnet run --project benchmarks/RoslynCodeLens.Benchmarks -c Release -- --filter "*FindDisposableMisuse*"`. Expected: this branch's mean is within 20 % of main's. Over that is a finding: profile `Search` state counts before going on. Write both means in the PR body. Remove the temporary worktree.

- [ ] **Step 6: Run the whole test project once.** `dotnet test tests/RoslynCodeLens.Tests`. Expected: all PASS. Then `docker ps`: no containers left from the run.

- [ ] **Step 7: Commit.** `fix: let the path search decide for locals a loop writes`. The body names #690 shape 10.
