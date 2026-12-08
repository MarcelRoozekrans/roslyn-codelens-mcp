# find_disposable_misuse: hand-offs through a local (#675) and on only some paths (#658)

## Intent

`find_disposable_misuse` decides whether a disposable local the method created leaves the method's hands. Two gaps make it wrong today:

- **#675, false positive.** A call result that can hold the value counts as a hand-off when it is returned or stored directly (`_items = With(items, s);`, `return AllOf(s);`), but not when it first goes through a local (`var next = With(items, s); _items = next;`). The second form is reported as `DisposableNotDisposed` (Warning) although the value ends up in the same place.
- **#658, false negative.** A hand-off on only some paths releases the local. `if (keep) _stream = s;` gets no finding, and `return keep ? new BufferedStream(s) : Stream.Null;` gets `OwnershipTransferred` (Info), which project health omits. Both leak `s` when `keep` is false.

The operator chose a strict rule for #658 (option 2 in the issue): a hand-off releases the local only when every normal path from the declaration releases it. A path that skips the hand-off is a leak and is reported at Warning. The operator chose to decide this with Roslyn's control-flow graph, not with a syntax rule.

## Goals

- #675: a call or user-defined-conversion result that can hold the value counts as handed on when it goes into a local whose value then leaves the method, the same way a constructor result already does.
- #658: a local is released only when no normal path from its declaration reaches the end of the method, or the local's next write, without passing a release.
- Common correct code stays unreported: an early `return s;` with a disposal on the remaining path, a try that returns the value with a catch that disposes and rethrows, a hand-off in both branches of an if/else or in every switch section, and a hand-off on one path with `Dispose()` on the other.

## Non-goals

- Exception paths. A call that throws is not followed, as today. Catch blocks are reached only through the CFG's own region semantics, not through an edge from each call.
- Pattern 2 (discarded creations) and how releases are recognised: dispose, using, return, store, `Interlocked`, delegate and wrapper rules stay as they are. Only *where* a release must happen changes.
- Proving that a branch condition is constant or correlated with another one (`if (keep) _s = s; if (!keep) s.Dispose();`). That stays a Warning, which is a known false positive and goes in SKILL.md.

## Anti-goals

- No new false Warnings for the shapes listed under Goals. If the CFG check cannot map a release or the local's declaration onto the graph, it must fall back to today's answer for that local. It must never report one it cannot justify.
- No noticeable slowdown on large solutions. The graph is built only for a method body with a local that today's analysis would release through something other than an every-path disposal or `using`, and at most once per body.

## Approaches considered

1. **Control-flow graph (chosen).** Build `ControlFlowGraph.Create` for the body and search it for a path from the declaration to the exit, or the local's next write, that passes no release. This handles if/else, early returns, `?:`, `??`, `?.`, switch, loops and try/catch/finally with one rule. It costs new CFG code in an analyzer that has none, and CFG operations are new instances that have to be matched back to the semantic model's operations by syntax.
2. **Narrow syntax rule.** Flag only a hand-off that is the sole statement of an else-less `if`, or one arm of `?:`. It is small, but other conditional shapes stay silent, so the gap narrows without closing. Rejected.
3. **Reuse the disposal every-path check (`RunsOnEveryPathAfter`).** It requires the release to be a later statement of the same block with nothing in between that can leave, so it would report `if (c) return s; s.Dispose();` and the try/return/catch-dispose-rethrow factory. Rejected for those false positives.

## Design

### #675: follow a call result into a local

`OwnershipAnalysis.IsReturnedOrStored` (`src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs`) gets the two cases `IsOwned(IOperation)` already has:

- `IVariableInitializerOperation` of a non-using local → `IsOwned(DeclaredLocal(initializer), initializer.Parent!.Syntax)`. A using local that the call result initialises disposes the result, not the argument, so it is not a hand-off and returns false, as today.
- `IAssignmentOperation` whose target is a local → `IsOwned(target.Local, assignment.Syntax)`. The existing case for a store outside the method stays.

`EachResultCanHold` still applies first, so `var ok = Validate(s);` of a `bool` hands nothing on.

### #658: every-path releases with the CFG

**Three outcomes per path.** For a local declared at `declarator`, each normal path from just after the declaration ends in exactly one of these:

- **released:** it passes a *full release*: a disposal, a `using` of the local, a return or store of the value, a hand-off to a call or conversion whose result leaves (including #675's new case), a delegate release, or a hand-off to a local whose value leaves on every path (recursive, see below);
- **transferred:** it passes a *wrapper hand-off* (a constructor argument whose creation is owned, today's `Transferred` case) and no full release after it;
- **leaked:** it reaches the method's exit, or a write to the local that is not a wrap of itself, or the declaration again through a loop back edge, without passing either.

The result for the local: **any** leaked path → `DisposableNotDisposed` (Warning); otherwise any transferred path → `OwnershipTransferred` (Info); otherwise released. This replaces the "first release found returns Released" loop in `Classify`. The per-reference tests that decide *whether a reference is a release* stay as they are (`IsOwned`, `IsDisposedOnEveryPath`, `IsReleasedByDelegate`, the constructor test, `proven`, `IsInDroppingWriteOfItself`, `IsWrapOfItself`).

A self-wrap `s = new BufferedStream(s)` keeps today's meaning: the old value lives on in the local, so the search continues through it, and a later full release counts as transferred, as `wrapped` does today.

**Short circuit.** If a reference is released by today's every-path disposal (`IsDisposedOnEveryPath`) or the local is a `using` local, the answer is released and no graph is built. That is today's fast path, and it is already proven on every path.

**Building and mapping.** The graph is built once per operation root with `ControlFlowGraph.Create` and cached next to `LocalReferenceIndex`. A release reference maps to the basic block whose operations, including the branch value, contain a node with the reference's syntax. The declaration maps to the block holding the declarator's initializer. A reference inside a lambda or local function maps to the block of the outer operation that contains the function, so a delegate release counts where the delegate is made. If any release, or the declaration, cannot be mapped, the local keeps today's answer (anti-goal).

**Search.** Depth-first from the declaration's block, starting after the declaration's own operation, over `FallThroughSuccessor` and `ConditionalSuccessor`. A block that holds a full release ends the path as released. A block that holds a wrapper hand-off marks the path as transferred and the search goes on, looking for a full release. These end the path as leaked: reaching `ControlFlowGraph.Exit`, a block that writes to the local (a non-wrap write), and reaching the declaration's block again. A branch whose `Semantics` is `Throw` or `Rethrow` ends the path and is not a leak. Visited sets are kept per state (block, transferred flag), so loops terminate.

- **Finally regions.** A branch that leaves a try region runs the finally blocks listed in `ControlFlowBranch.FinallyRegions`. A full release in one of those blocks that runs on every path through that finally region counts for the branch. "Every path through the finally region" is the same search confined to the region.
- **Null checks.** A conditional branch whose condition is a null test of the local, or of a capture the CFG made from it (`s?.Dispose()`, `if (s != null) s.Dispose();`, `s is not null`, `s is { }`), does not follow the edge on which the value is null. Nothing is held there. This generalises today's `NullGuardOf` to the graph.
- **Catch regions.** These are not reached from the try body through edges, which matches the non-goal on exception paths. A release inside a catch that rethrows ends that path as not-a-leak anyway.

**Recursion through locals.** `IsOwned(ILocalSymbol, start)` (`LeavesFrom`) answers "does the value in this other local leave on every path from `start`". It uses the same three-outcome search, so `var t = s; if (k) _f = t;` leaks `s`. A wrapper-only outcome for the inner local counts as not owned, as today. The `_owned` cache and its cycle guard stay.

### Documentation

- `plugins/roslyn-codelens/skills/roslyn-codelens/SKILL.md`, `find_disposable_misuse` entry: remove "a hand-off on only some paths still counts". Say instead that a hand-off releases the local only when every normal path from its declaration disposes, returns, stores or hands it on; that a path skipping it is reported as `DisposableNotDisposed`; that a call result kept in a local counts when that local's value leaves; and that conditions are not correlated (`if (k) _s = s; if (!k) s.Dispose();` is reported).
- The matching sentence in `README.md`, and any docs-site page that repeats it.

### Tests

Fixtures go in `tests/RoslynCodeLens.Tests/Fixtures/TestSolution/DisposableFixture/`, probably a new `Paths.cs`, and tests in a new `FindDisposableMisusePathTests.cs` next to `FindDisposableMisuseFlowTests.cs`, in the same style.

- #675: both methods from the issue are not reported, and a `bool` result kept in a local is still reported.
- #658, reported at Warning: `Load` and `Open` from the issue; an else-less `if` store; a hand-off in only one switch section; `var t = s; if (k) _f = t;`; a hand-off inside a loop body that the loop may skip; correlated conditions.
- Not reported: an early return with a later dispose; try/return with catch-dispose-rethrow; if/else stores on both branches; a hand-off with a dispose on the other branch; a dispose in `finally`, null-guarded or with `?.`; a store followed by a loop that does not touch the local.
- Info: a wrapper on every path with no full release (today's case); a wrapper on one branch with a full release on the other.
- Every existing `FindDisposableMisuse*Tests` and `GetProjectHealthDisposableInfoTests` keeps passing unchanged. A change to an existing expectation is a design change that goes back to the operator.

## Calls made after the builder check

These are design calls, not the operator's. Each one says why.

- **Which `IsOwned(ILocalSymbol, start)` callers use the graph.** Only the hand-off-to-local chain uses it: the calls from `IsOwned(IOperation)` and `IsReturnedOrStored` for a value that goes into another local. `IsStructLocalHeldOutside`, the `IsHeldOutside` family and the replaced-before-disposal paths keep today's ordering logic, and so do their existing Warning expectations (`StoredInLocalStoredBeforeOnOnePath`, `StoredInHolderCreatedOnOneBranchStoredOnTheOther`). Reason: those paths already report the conditional shapes at Warning, and rewriting them would widen the change without closing a known gap. `LeavesFrom` gets a flag, or a sibling method, so that only the hand-off chain runs the search.
- **Release nodes for the graph.** A disposal of the local counts as a full release in the block that holds it, wherever that block is: `DisposalOf` non-null for the reference, which covers `s.Dispose()`, `s?.Dispose()`, `DisposeAsync`, `using (s)` and a using local initialised from `s`. The every-path requirement now comes from the search, so the per-statement every-path test is not applied to these nodes. A constructor argument whose creation is owned (`IsOwned(creation)`) is a wrapper hand-off, as today. Whether the wrapper is then disposed in a branch is decided by `IsOwned(creation)`, which is unchanged.
- **Locals declared in a lambda or local function.** The graph is built for the innermost function that declares the local: `ControlFlowGraph.Create` for the member body, and `GetAnonymousFunctionControlFlowGraph` or `GetLocalFunctionControlFlowGraph` for a nested function. The cache key is that function's operation. Reason: falling back would leave #658 open for every local declared in a lambda.
- **Order within a block.** Operations inside a block are ordered by index. The search for the declaration's block starts after the declarator's operation. A path that reaches the declaration's block again, without passing a release after the declaration, is leaked: the next iteration overwrites the value.
- **Benchmark.** Run `CodeGraphBenchmarks.FindDisposableMisuse` before and after, one run at a time under the test guard, and put the numbers in the PR.
- **Reassignment is a leak (operator, 2026-12-05).** A non-wrap write to the local on a path that has not released the value is leaked. `LocalReturnedBeforeReassignment` (`FindDisposableMisuseFlowTests.cs:2047`) flips from not reported to `DisposableNotDisposed` (Warning).
- **Existing expectations.** A plan task scans every existing `FindDisposableMisuse*` test against the new rule before any code changes. Each expectation that would flip goes to the operator in one batch.

## Left to the builder

- How to factor the search (a small `HandOffPaths` class next to `OwnershipAnalysis`, or methods on it).
- The exact mapping helper from a syntax node to a basic block, and how to treat a block that holds both a release and a non-wrap write. Order within the block decides.
- Whether a benchmark is needed. If `FindDisposableMisuse` is in `benchmarks/`, run it before and after and report the numbers in the PR.
