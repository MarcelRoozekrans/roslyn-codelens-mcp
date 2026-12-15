# find_disposable_misuse: per-path holder set (#690)

**Status:** approved by the operator on 2026-12-15.

## Why

`find_disposable_misuse` gives false `DisposableNotDisposed` Warnings for correct code in which the value moves between locals, loop passes and containers, and it misses one `OwnershipTransferred` Info. Every case listed in #690 has the same cause. The path search in `HandOffPaths` follows one local, and everything about the other locals that hold the value is settled per method before the search starts, when it has to be settled per path:

- `IsOnBackEdgeOfWrite` drops every reference inside a loop that writes the local, so `previous = current` and `s.Dispose()` inside a rotation or retry loop never become marks.
- `Folded` takes an alias's marks only when source order proves that both locals still hold the value. Otherwise it drops the fold, or `SplitsInSourceOrder` sends the whole local back to the source order.
- Each container gets one drop group for the whole method. Nothing resets the group, and a copy shares it.
- `IsWrappedInItselfBefore` judges a self-wrap by source order, after the search.

The fix makes the search track, per path, **which places hold the value**: locals and containers. Copies, loop passes and refills then follow from the graph, without rules for each shape.

## Goals

The [#690](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/690) issue and its comments list these shapes. Each becomes a test that is green after the change:

| # | Shape | Today | After |
|---|-------|-------|-------|
| 1 | Loop rotation: `previous = current; current = new(); previous.Dispose();`, then `_stream = current` | Warning | not reported |
| 2 | Retry loop: `if (Init(s)) { _stream = s; return; } s.Dispose(); s = new();` | Warning | not reported |
| 3 | A copy cleared on the branch that disposes the value: `t = s; if (k) { t = null; s.Dispose(); } else _stream = t;` | Warning | not reported |
| 4 | `if (k) return s; s = new BufferedStream(s); return s;` | Released, no Info | `OwnershipTransferred` Info |
| 5 | `if (k) _stream = s; else Task.Run(() => s.Dispose());`, and the same with `xs.ForEach(_ => s.Dispose())` | Warning | not reported |
| 6 | A jump that bypasses a write to an alias: `goto Publish; t = other; s.Dispose(); Publish: _stream = t;` | Warning | not reported |
| 7 | A nested container stored, then cleared on one path (the `items`/`outer` example) | Warning | not reported |
| 8 | A tuple copy, with the original cleared after the copy: `copy = pair; pair.Item1 = null; _pair = copy;` | Warning | not reported |
| 9 | A container refilled in a later loop pass: `Array.Clear(items); continue;`, then the next pass stores a new array | Warning | not reported |
| 10 | A dispose-only rotation with no hand-off: rotation 1 ending in `current.Dispose()` instead of a store | probably a Warning (from the source-order fallback); a test confirms this first | not reported |

Every shape gets a control beside it that is still reported: the rotation without `previous.Dispose()`, the retry loop without `s.Dispose()`, the cleared copy without the disposal, a tuple cleared *before* the copy, an array cleared and then stored in the same pass, a drop through one reference to an array that another local also references, and a delegate that is neither run at once nor stored (`Action a = () => s.Dispose(); a();` beside a hand-off).

## Non-goals

- Exception paths stay as they are. A throw while some place still holds the value ends the path with no outcome. A throw after the value is lost follows `HandlersOf`, unchanged.
- No interprocedural tracking. A call such as `Mutate(items)` that changes a container out of sight stays the known limit documented on `VisibleChangesOf`.
- Locals declared in another function (a lambda or a local function) are not places, as today.
- The rules for which reference releases, hands on or wraps the value (`IsOwned`, `DisposalOf`, `IsStoredOutside` and the rest) do not change. Only *where and when they count* moves into the search.

## Anti-goals

- **A missed leak is worse than a false warning.** Wherever the model cannot tell whether a place holds the value, it must take the answer that reports (the place does not hold it), or hand the local to the source order, as today. It must never take the answer that hides a leak.
- No change to results outside these shapes. The existing suites (`FindDisposableMisusePathTests`, `…OwnershipTests`, `…FlowTests`, `…FluentTests`, `…TaskTests`, `…TypeParameterTests`, `…ToolTests`, `GetProjectHealthDisposableInfoTests`) must pass without edits to their expectations. If one has to change, it is a finding to raise, not to adjust quietly.
- No noticeable slowdown. `HandOffPaths.DefaultBudget` (100 000 states) stays, and the benchmarks in `benchmarks/RoslynCodeLens.Benchmarks` must not regress noticeably on `find_disposable_misuse`.

## Approaches considered

1. **Holder set (chosen).** The search state carries the set of places that hold the original value on that path. Each mark becomes an event on places. This removes the four per-method rules above instead of adding to them. It is the largest change to `HandOffPaths` and `MarksOf`.
2. **Patch each shape.** Keep the one-local model and add a per-path wrapped flag, a fill mark that resets a container group, a copy point for tuples, and alias holding for direct copies only. This is a smaller diff, but every shape gets its own rule, and the alias shapes (1, 3, 6) still need per-path holding, which is approach 1 under another name.
3. **Reuse the roslyn-analyzers dispose analysis** (the points-to analysis behind CA2000, in Analyzer.Utilities). It is not a public API (it ships only as source), so it would mean vendoring a large engine, and the hand-off semantics this tool has built up would be lost.

The operator picked 1, and asked for shape 10 to be in scope.

## Design

### Places

A **place** is one thing that can hold the value created at the origin (the declarator or assignment being classified):

- **Local place:** a local of the origin's function that holds the value itself (`var t = s;`) or a wrapper of it (`var h = new Holder(s);`). The origin local is place 0.
- **Container place:** an array, collection or tuple that holds the value and is kept in a local of that function. A *value-type* container (a tuple) is a place per local: `var copy = pair;` makes a new place, and a drop through `pair` leaves `copy` alone (shape 8). A *reference-type* container (an array or a collection) has two kinds of place. There is one **object place** per creation site (`new[] { s }`, `new List<Stream> { s }`, a collection expression). Each local that references the object also gets a **local place** that says whether the local still refers to it. (Builder-check answer, approved by the operator on 2026-12-15.) The rules for reference-type containers:
  - A creation that fills the object is `Set(object, from)`, and the assignment that puts it in a local is `Set(local, {object})`. A copy `b = a` is `Set(b, {a})`, and any other write to `b` is `Clear(b)` and leaves the object alone.
  - A release through a local requires both the local's place and the object's place.
  - A visible change through any local that is ever bound to the object clears the object place, whether or not the local still holds it on that path. A local that no longer holds the tracked object may hold it by a route the search does not follow, such as `b = Get(a)`, so clearing always is the side that reports. This matches today's drop group.
  - A second run of the creation site makes a new object. It sets the object place from its operands again, so a later pass that fills it again holds the value again (shape 9). It also clears every local place bound to the object except the one being assigned: such a local still refers to the old object, and the search no longer tracks what that object holds. A store of the same cleared array still sees the drop, because nothing ran the creation again in between.

Places are found the same way `Folded` and `TargetOf` find targets today: starting at the origin local, follow every reference whose value goes into another local of the same function, directly, through a constructor (a wrapper place) or through an array, collection or tuple (a container place). Repeat from each new place. The search keeps the restrictions `Folded` has on which locals it follows: not a using local, not a local of another function, not through a conditional, `??` or switch arm (`IsArmOnTheWay`), and not a container changed inside a lambda or local function (`VisibleChangesOf` returning null). A target that fails one of these is not a place. The reference that feeds it is judged as today, by whether that local's value leaves (`IsOwned`).

There are at most 64 places, so a set fits in a `ulong`, as the drop groups do today. With more, the source order decides. The same goes for any place that `IsWrittenOutOfOrder` rejects.

### Events (marks)

Every reference of every place in the origin's function becomes a mark, wherever it is in source order. The graph places the marks, and the loss rules below decide what a mark means on each path. This replaces the `position <= start` skip, `IsOnBackEdgeOfWrite` in `MarksOf`, and `Folded`'s source-order guards (`FirstReplacingWrite`, `SplitsInSourceOrder`, `IsReachedOnlyThrough`, the "no inner mark after a write to `local`" check).

| Event | Made by | Effect on the path state |
|-------|---------|---------------------------|
| `Set(place, from, wrapped)` | a write whose right-hand side holds the value from the places in `from`: a copy `t = s`, a fill `new[] { s }` or `(s, 0)`, a wrapper `new Holder(s)`, a self-wrap `s = new BufferedStream(s)` | `place` holds exactly when every place in `from` holds. `place` is wrapped when `wrapped` is set or any place in `from` is wrapped. `place` is no longer known null. |
| `Clear(place, nulls)` | any other write to the local, and each visible change of a container (`VisibleChangeAt`) | `place` no longer holds. With `nulls` (a write of `null` or `default`), the local is known null. |
| `Release(requires, kind)` | a reference that releases or hands on the value, as `AddMarks` decides today: a disposal, a return, a store, a hand-on, a delegate release, a wrapper hand-off | Counts only when every place in `requires` holds. A full release through no wrapped place ends the path as released. A wrapper hand-off, or a full release through a wrapped place, marks the path as transferred and goes on. |

`requires` lists the place the reference reads, plus the places it reaches the value through. For a reference through `outer` in `outer = new[] { items }`, it is `{outer, items}`: clearing `items[0]` empties `outer` too, because `outer` holds the value only through the `items` array.

A self-wrap is a `Set` of a place from itself with `wrapped` set, so a later full release of that place is a hand-off of the wrapper (shape 4). This replaces `IsWrappedInItselfBefore` when the graph decides.

The search starts just after the origin with only place 0 holding the value. When a path reaches the origin again, the origin writes a new value into place 0, so for the value being followed that is `Clear(0)`. Place 0 also stops being wrapped and known null, and the transferred flag stays as it is, because it belongs to the followed value's path. The path goes on with the other places. It no longer ends as lost there. A value still held by another place, such as `previous` in rotation 1, is followed further. One held by no place is lost, because no place can get it back. The controls depend on this: in the retry loop without `s.Dispose()`, the next pass's `s = new()` clears the only place, and the path is lost.

This is what makes per-pass tracking sound for a creation. Every run of the origin starts the new value in the same state as the first one (only place 0 holds it), so the search from that state already covers every later value. A search that starts at a copy, such as `t = s` reached through `IsOwned(local, start, everyPath)`, uses the same `Clear(0)` rule. That under-counts the places holding the value, which can only add a report, never hide one. (Builder-check answer, approved by the operator on 2026-12-15.)

### Path state and outcomes

The search state becomes `(block, Held, Wrapped, KnownNull, Transferred)`, with three `ulong` masks over places. It replaces `Content` and `Dropped`.

- **Exit:** a path that completes normally while not released is lost (a leak), or transferred if it passed a hand-off, as today.
- **Throws:** while `Held` is not empty, a throw ends the path with no outcome. Today that is the rule while `Content == Original`. Once `Held` is empty, a throw follows `HandlersOf` and the finally rules exactly as a throw after a write does today.
- **Null tests:** a null test of a local whose place holds the value does not take the null edge. A test of a local that is known null takes only the null edge. A test of any other local takes both. This generalises `BranchesTaken`, and it covers aliases without the separate `held` set.
- **Finally regions:** `FinallyEnds` is cached by `(region, entry state)` as today, with the new state as the key.

`Classify` maps the worst outcome as today. Leaked becomes `Kept`, and Transferred becomes `Transferred`. Released becomes `Released`, with no `IsWrappedInItselfBefore` check, because the wrapped mask already turned such paths into Transferred.

### Delegates run at once (shape 5, decided on #690)

A lambda or a `Dispose` method group passed straight to `List<T>.ForEach`, `Array.ForEach`, any `System.Threading.Tasks.Parallel` method or `Task.Run` releases the value at that call: it is a `Release` at the call, as a disposal is. `ForEach` and `Parallel.*` run the delegate before they return, so a later write to the local does not matter. `Task.Run` runs it later, so it keeps the condition that `IsReleasedByDelegate` puts on stored delegates: no write to the local after the origin. Any other delegate still releases the value only when the delegate itself is returned or stored.

### Routing (shape 10)

Today the graph decides only when some reference hands the value on (`HasHandOff`). From now on it also decides when a reference of the local sits in a loop that writes the local but does not contain the origin. That is the old `IsOnBackEdgeOfWrite` test, now used only to route. `IsDisposedOnEveryPathFrom` skips its fast path for such a local, so the graph decides. `ClassifyInSourceOrder` stays as the fallback for a graph that cannot place a mark, and keeps its own back-edge rule there.

### Code that goes away, or changes role

- `Folded`, `FirstReplacingWrite`, `ReplacingWriteAfter`, `SplitsInSourceOrder` and the alias list of `IsCopyOf`: replaced by place discovery and `Set` events. `IsCopyOf`'s conversion rule (only identity and reference conversions keep the value) stays, as the rule for when a copy is a `Set` and when it is a `Clear`.
- `PathMark.Groups`, `PathMarkKind.Drop` and `SelfWrap`, the `_groups` counter: replaced by the place masks.
- `IsWrappedInItselfBefore`: kept only for the source-order fallback.
- `IsOnBackEdgeOfWrite`: kept for routing and for the source-order fallback.

## Constraints

- Roslyn's `ControlFlowGraph` and the existing `Locate` mapping, unchanged. A mark that cannot be located still makes the whole local fall back to the source order.
- One `HandOffPaths` per method body and the 100 000-state budget, both unchanged.
- The comment style in these files: each rule is explained above the member that implements it, with a code example. Keep that style for the new members.
- The `Known limit:` comments in the tests stay true, or are updated in the same change if a limit is lifted.

## Left to the builder

- How events are represented in `PathMark` (new kinds or a new record) and how the masks are threaded through `Walk`, `BranchEnds`, `ThroughFinallies` and `FinallyEnds`.
- How to split the work into commits and plan tasks. A sensible order: the delegate rule (independent), then the state change with no behaviour change (place 0 only, with the existing tests as the net), then aliases, then containers, then routing.
- Test placement: a new `FindDisposableMisuseHolderTests` class in the style of `FindDisposableMisusePathTests` (one method per case, a control beside each), or more cases in that class.
- Whether to keep `IsOnBackEdgeOfWrite`'s name once routing is its only graph-side use.
