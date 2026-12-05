# find_disposable_misuse every-path hand-offs Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A call result kept in a local counts as a hand-off (#675). A hand-off releases a disposable local only when every normal path from its declaration releases it (#658).

**Architecture:** #675 adds two cases to `OwnershipAnalysis.IsReturnedOrStored`. #658 adds a control-flow-graph search, `HandOffPaths`, in its own file. `Classify` and the hand-off-to-local chain of `LeavesFrom` collect release, wrapper and write marks for a local and ask the search for the worst outcome over all paths. Locals with no hand-off references keep today's answer and never build a graph.

**Tech Stack:** C#, .NET 10, Roslyn `Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-05-675-658-disposable-handoff-paths-design.md`

## Global Constraints

- Any leaked path → `DisposableNotDisposed` (Warning). Otherwise any wrapper-only path → `OwnershipTransferred` (Info). Otherwise not reported.
- Paths ending in `throw` or a rethrow are not leaks. Exception edges from calls are not followed.
- If the declaration or any mark cannot be mapped onto the graph, the local keeps today's answer. Never report what the search cannot justify.
- The graph is built only when the local has at least one hand-off reference (store, return, call or conversion hand-off, delegate release, or wrapper), at most once per declaring function.
- Only the hand-off-to-local chain (`IsOwned(IOperation)` and `IsReturnedOrStored` going into another local) uses the search. `IsStructLocalHeldOutside`, the `IsHeldOutside` family and the replaced-before-disposal paths are unchanged.
- The only approved change to an existing expectation is `LocalReturnedBeforeReassignment` (`FindDisposableMisuseFlowTests.cs:2047`), which becomes a Warning. Any other existing test that changes result: stop and report it to the operator. Do not edit it.
- No Co-Authored-By trailer and no session links in commits. No nested parentheses in commit bodies.
- One `dotnet test` at a time, and only the named test classes. `--filter FullyQualifiedName~Di`-style broad filters are forbidden. Use `--filter "FullyQualifiedName~FindDisposableMisuse|FullyQualifiedName~HandOffPaths|FullyQualifiedName~GetProjectHealthDisposableInfo"`.

## Review Focus

1. **`?.Dispose()` and `if (s != null) s.Dispose()` inside `finally` after a conditional store.** These are expected to be released. The CFG splits the null check into its own branch, so the null-edge pruning must recognise the capture the CFG makes for `?.` (a `IFlowCaptureReferenceOperation` of a capture whose value is the local). Pinned by `HandOffPathsTests.NullConditionalDisposeInFinally_AfterConditionalStore_IsReleased`.
2. **A hand-off inside `using`/`foreach`/`lock` bodies.** These lower to try/finally regions in the CFG, and the search must not mistake the compiler's own finally for a leak. Pinned by `HandOffPathsTests.StoreInsideLockBody_IsReleased`.
3. **Async methods and iterators.** An `await` or `yield return` between the declaration and the store must not break mapping. Pinned by `FindDisposableMisusePathTests` cases `StoredAfterAwaitOnOneBranch` (Warning) and `StoredAfterAwait` (not reported).
4. **Expression-bodied members and local functions.** These have no block body. The declaring function's graph must be found for a local declared in a local function or a lambda. Pinned by `HandOffPathsTests.LocalInLambda_ConditionalStore_IsLeaked` and `FindDisposableMisusePathTests` case `LocalFunctionConditionalStore`.
5. **Pattern switch expressions with a hand-off in one arm** (`_f = k switch { 1 => new Holder(s), _ => null };`). These must be Warning with a full release nowhere else. Pinned by `FindDisposableMisusePathTests` case `WrapperInOneSwitchArmStored`.

---

### Task 1: #675, a call result kept in a local counts as a hand-off

**Files:**
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs`, method `IsReturnedOrStored` (about line 1029)
- Create: `tests/RoslynCodeLens.Tests/Tools/FindDisposableMisusePathTests.cs`

**Interfaces:**
- Produces: the test class `FindDisposableMisusePathTests` with a `Source` constant holding a `namespace Paths;` `public sealed class Cases`, and `HitsIn(string method)`. Copy `Load`, `WithoutTestFrameworks`, `Errors`, the `Analysis` lazy and `HitsIn` from `FindDisposableMisuseFlowTests` (lines 2539-2586 and 3201-3204), with `"Paths.cs"` as the file name. Task 3 adds cases to the same `Source` and theories.

- [ ] **Step 1: Write the failing tests.** `Source` holds `Widget`, `Registry` (both methods from #675, verbatim from the spec's issue) inside `Cases`, plus the control `KeptInBoolLocal`: `var w = new Widget(); var ok = Validate(w); _ok = ok;` with `static bool Validate(Widget w) => true;`. Tests:
  - `SourceCompiles` asserts `Errors(Analysis.Value.Loaded)` is empty.
  - `[Theory] Released_IsNotReported(method)` with `[InlineData("CallResultInLocalStored")]` and `[InlineData("CallResultInLocalReturned")]`, renamed from the issue's `Open`/`Snapshot`, asserts `Assert.Empty(HitsIn(method))`.
  - `[Theory] Kept_IsReportedAsNotDisposed(method, snippet)` with `[InlineData("KeptInBoolLocal", "w = new Widget()")]` asserts a single hit with `Pattern == DisposableNotDisposed`, `Severity == Warning`, and `Snippet == snippet`.
- [ ] **Step 2: Run** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~FindDisposableMisusePathTests"`. Expected: the two `Released_IsNotReported` cases FAIL with one Warning hit each. The control passes.
- [ ] **Step 3: Add the two cases to `IsReturnedOrStored`'s switch,** before `_ => false`, mirroring `IsOwned(IOperation)`:
  - `IVariableInitializerOperation initializer when !DeclaredLocal(initializer).IsUsing` → `IsOwned(DeclaredLocal(initializer), initializer.Parent!.Syntax)`
  - In the existing `IAssignmentOperation` arm: a local target → `IsOwned(target.Local, assignment.Syntax)`, otherwise the current `IsStoredOutside`.
  - Update the comment above `IsReturnedOrStored` to name the local case.
- [ ] **Step 4: Run** the same filter. Expected: PASS. Then run the full disposable filter from Global Constraints. Expected: PASS, with no change to existing expectations.
- [ ] **Step 5: Commit** `fix(find_disposable_misuse): follow a call result kept in a local into a store or return` with body `Closes #675.`

### Task 2: `HandOffPaths`, the every-path search over the control-flow graph

**Files:**
- Create: `src/RoslynCodeLens/Tools/HandOffPaths.cs`
- Create: `tests/RoslynCodeLens.Tests/Tools/HandOffPathsTests.cs`

**Interfaces:**
- Produces, all `internal`, in namespace `RoslynCodeLens.Tools`:
  ```csharp
  internal enum PathOutcome { Released, Transferred, Leaked }      // ordered: worse is greater
  internal enum PathMarkKind { FullRelease, WrapperHandOff, Write }
  internal readonly record struct PathMark(SyntaxNode Node, PathMarkKind Kind);

  internal sealed class HandOffPaths(SemanticModel semanticModel)
  {
      // The worst outcome over every normal path from just after `start` (a declarator or an
      // assignment) in the function declaring `local`, or null when `start` or a mark cannot be
      // mapped onto that function's graph.
      public PathOutcome? WorstPath(ILocalSymbol local, SyntaxNode start, IReadOnlyList<PathMark> marks);
  }
  ```
- One `HandOffPaths` per method body. It caches one `ControlFlowGraph` per declaring function: the member's graph from `ControlFlowGraph.Create(semanticModel.GetOperation(body-owner))`, and nested graphs via `GetAnonymousFunctionControlFlowGraphInScope` / `GetLocalFunctionControlFlowGraphInScope`. The declaring function is found from `local.ContainingSymbol`.

**Search, as the spec defines it:**
- **Mapping.** A syntax node maps to the (block, operation index) of the first operation in block order whose syntax span contains it. `BranchValue` counts as index `Operations.Length`. A node inside a nested lambda maps to the outer operation that contains the lambda.
- **Start.** The search begins in `start`'s block, at the index after `start`'s operation.
- **Walk.** Within a block, marks are walked in operation-index order. `FullRelease` ends the path as Released. `WrapperHandOff` sets the transferred flag and continues. `Write` ends the path as Leaked, unless the transferred flag is set, in which case it ends as Transferred. Reaching `ControlFlowGraph.Exit`, or `start`'s own block again before `start`'s index, ends the path as Leaked, or Transferred when flagged. A branch with `Semantics` `Throw` or `Rethrow` ends the path with no outcome.
- **Visited key:** (block ordinal, transferred flag).
- **Finally.** For a branch with non-empty `FinallyRegions`, a region counts as a full release when every path from the region's first block to its end passes a `FullRelease`, using the same walk confined to the region. Such a branch ends as Released.
- **Null edges.** A conditional branch is not followed on the edge where the local, or a flow capture of it, is null. The condition is an `IIsNullOperation` or a null comparison or pattern on an `ILocalReferenceOperation` of `local`, or on an `IFlowCaptureReferenceOperation` whose capture's value is one.

- [ ] **Step 1: Write the failing tests.** `HandOffPathsTests` compiles a snippet with `RenameTestWorkspace` as `FindDisposableMisuseFlowTests.Load` does. Add a helper `Outcome(string method, params (string text, PathMarkKind kind)[] marks)`. It finds the method's first declarator of `s`, maps each mark to the smallest syntax node in the method whose `ToString()` equals `text`, and returns `new HandOffPaths(model).WorstPath(local, declarator, marks)`. One `[Fact]` per case, asserting the outcome:
  - `StraightLineStore_IsReleased`: `var s = Make(); _f = s;` with mark `_f = s` FullRelease → `Released`
  - `ElselessIfStore_IsLeaked`: `if (k) _f = s;` → `Leaked`
  - `StoreOnBothBranches_IsReleased`: `if (k) _f = s; else _g = s;` with two marks → `Released`
  - `EarlyReturnThenDispose_IsReleased`: `if (k) return s; s.Dispose(); return null;` with marks `return s;` and `s.Dispose()` → `Released`
  - `TryReturnCatchDisposeRethrow_IsReleased`: `try { Init(s); return s; } catch { s.Dispose(); throw; }` → `Released`
  - `ThrowOnSkippedPath_IsReleased`: `if (!k) throw new InvalidOperationException(); _f = s;` → `Released`
  - `NullConditionalDisposeInFinally_AfterConditionalStore_IsReleased`: `try { if (k) { _f = s; s = null; } } finally { s?.Dispose(); }` with marks: store FullRelease, `s = null` Write, `s?.Dispose()` FullRelease → `Released`
  - `NullGuardedDisposeOnOtherPath_IsReleased`: `if (k) _f = s; else if (s != null) s.Dispose();` → `Released`
  - `StoreInsideLockBody_IsReleased`: `lock (_gate) { _f = s; }` → `Released`
  - `StoreInLoopBodyThatMaySkip_IsLeaked`: `while (k) { _f = s; k = false; }` → `Leaked`
  - `DeclaredInLoop_ReachedAgainWithoutRelease_IsLeaked`: `while (k) { var s = Make(); if (k) continue; _f = s; }` → `Leaked`
  - `WriteBeforeRelease_IsLeaked`: `if (k) return s; s = Other(); return s;` with marks `return s;` (first) FullRelease and `s = Other()` Write → `Leaked`
  - `WrapperOnly_IsTransferred`: `_h = new Holder(s);` as WrapperHandOff → `Transferred`
  - `WrapperOnOneBranchReleaseOnOther_IsTransferred`: `if (k) _h = new Holder(s); else s.Dispose();` → `Transferred`
  - `WrapperThenFullRelease_IsReleased`: `var h = new Holder(s); s.Dispose();` with the wrapper and then the full release → `Released`
  - `LocalInLambda_ConditionalStore_IsLeaked`: `Action a = () => { var s = Make(); if (k) _f = s; };` → `Leaked`
  - `UnmappableMark_IsNull`: a mark node from another method → `null`
- [ ] **Step 2: Run** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~HandOffPathsTests"`. Expected: compile failure, because `HandOffPaths` does not exist.
- [ ] **Step 3: Implement `HandOffPaths`** in `src/RoslynCodeLens/Tools/HandOffPaths.cs` as specified above. Keep the comments in the style of `FindDisposableMisuseLogic.cs`: each method says what it decides and why.
- [ ] **Step 4: Run** the same filter. Expected: all PASS.
- [ ] **Step 5: Commit** `feat(find_disposable_misuse): add a control-flow search for releases on every path` with body `Groundwork for #658.`

### Task 3: #658, use the search in `Classify` and the hand-off-to-local chain

**Files:**
- Modify: `src/RoslynCodeLens/Tools/FindDisposableMisuseLogic.cs`: `AnalyzeBody` (about line 104), `OwnershipAnalysis` constructor, `Classify` (about line 890), `LeavesFrom` (about line 1216), and the two `IsOwned(target.Local, …)` and `IsOwned(DeclaredLocal(initializer), …)` call sites in `IsOwned(IOperation)` and `IsReturnedOrStored`
- Modify: `tests/RoslynCodeLens.Tests/Tools/FindDisposableMisusePathTests.cs`
- Modify: `tests/RoslynCodeLens.Tests/Tools/FindDisposableMisuseFlowTests.cs:2641`: move `LocalReturnedBeforeReassignment` from `Released_IsNotReported` to `Kept_IsReportedAsNotDisposed` with snippet `"s = new MemoryStream()"`
- Modify: `plugins/roslyn-codelens/skills/roslyn-codelens/SKILL.md:246`, `README.md:63`

**Interfaces:**
- Consumes: `HandOffPaths.WorstPath`, `PathMark`, `PathMarkKind`, `PathOutcome` (Task 2).
- `AnalyzeBody` creates one `HandOffPaths` per operation root, next to `indexes`, and passes it to `new OwnershipAnalysis(index, semanticModel, interlocked, paths)`.
- New private `OwnershipAnalysis` method:
  ```csharp
  // Every reference after `start` that releases, wraps or overwrites the local's value, as marks
  // for the path search, and whether any of them is a hand-off rather than a disposal.
  private (List<PathMark> Marks, bool HasHandOff) MarksOf(ILocalSymbol local, SyntaxNode start);
  ```
  - FullRelease: `DisposalOf` non-null on the reference (including a using that the local initialises), `IsOwned(reference)`, or `IsReleasedByDelegate`.
  - WrapperHandOff: a constructor argument whose creation is owned.
  - Write: a write that is not `IsWrapOfItself`.
  - `proven` and `IsInDroppingWriteOfItself` filter references as `Classify` does today.
- `LeavesFrom(local, start)` gains a parameter `bool everyPath`. Only the two hand-off-to-local call sites pass `true`. `IsStructLocalHeldOutside`, `IsHeldOutside` and the replaced-before-disposal callers pass `false`, which keeps today's code path. The `_owned` cache key becomes (local, start, everyPath).

**Rule in `Classify` and `LeavesFrom(everyPath: true)`:**
1. A using local, or any reference released by `IsDisposedOnEveryPath`, gives today's answer at once. No graph.
2. `MarksOf`. If `HasHandOff` is false, return today's answer: the existing loop, kept as a private method.
3. Otherwise `WorstPath`. `null` gives today's answer. `Leaked` gives `Kept`. `Transferred` gives `Transferred`. `Released` gives `Released`, or `Transferred` when `wrapped`, as today. For `LeavesFrom`, only `Released` counts as owned.

- [ ] **Step 1: Write the failing tests.** Add cases to `FindDisposableMisusePathTests.Source`:
  - **Warning** (to `Kept_IsReportedAsNotDisposed`, snippet `s = File.OpenRead(path)` or `s = new MemoryStream()`):
    - `Load` and `Open` from #658, verbatim
    - `StoredInOneSwitchSection`
    - `AliasStoredConditionally`: `var t = s; if (k) _f = t;`
    - `StoredInLoopThatMaySkip`
    - `CorrelatedConditions`: `if (k) _f = s; if (!k) s.Dispose();`
    - `StoredAfterAwaitOnOneBranch`
    - `LocalFunctionConditionalStore`: the local is declared inside a local function
    - `WrapperInOneSwitchArmStored`: `_h = k switch { 1 => new Holder(s), _ => null };`
    - `CallResultInLocalStoredConditionally`: #675's shape with `if (k)` before the store
  - **Not reported** (to `Released_IsNotReported`):
    - `EarlyReturnThenDispose`
    - `TryReturnCatchDisposeRethrow`
    - `StoredOnBothBranches`
    - `StoredOrDisposed`
    - `StoredThenNullConditionalDisposeInFinally`
    - `StoredAfterAwait`
    - `StoredThenUnrelatedLoop`
  - **Info** (new theory `HandedToAWrapper_IsTransferred`, asserting `OwnershipTransferred` and `Info`):
    - `WrapperStored`
    - `WrapperOnOneBranchDisposedOnOther`
  - In `FindDisposableMisuseFlowTests`, move `LocalReturnedBeforeReassignment` as listed under Files.
- [ ] **Step 2: Run** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~FindDisposableMisusePathTests|FullyQualifiedName~FindDisposableMisuseFlowTests"`. Expected: the new Warning cases and `LocalReturnedBeforeReassignment` FAIL as not reported, and `Open` fails as Info. The rest PASS.
- [ ] **Step 3: Implement** the `AnalyzeBody`, `OwnershipAnalysis`, `MarksOf`, `Classify` and `LeavesFrom(everyPath)` changes as specified. Update the comments on `Classify`, `IsOwned(IOperation)` and `LeavesFrom` to state the every-path rule.
- [ ] **Step 4: Run** the full disposable filter from Global Constraints. Expected: PASS. **Gate:** if any existing test other than `LocalReturnedBeforeReassignment` fails, stop. List each one with its method, its old expectation and its new result, and report them to the operator. Do not edit those tests.
- [ ] **Step 5: Update the docs.** In SKILL.md line 246 and README.md line 63, replace "a hand-off on only some paths still counts" with wording that says:
  - a hand-off releases the local only when every normal path from its declaration disposes, returns, stores or hands it on;
  - a path that skips it, or overwrites the local first, is reported as `DisposableNotDisposed` (warning);
  - a call or conversion result kept in a local counts when that local's value leaves;
  - conditions are not correlated, so `if (k) _s = s; if (!k) s.Dispose();` is reported.

  Use the anti-slop skill on the new sentences.
- [ ] **Step 6: Benchmark.**
  - Run `dotnet run --project benchmarks/RoslynCodeLens.Benchmarks -c Release -- --filter "*FindDisposableMisuse*"` on this commit, and again on `origin/main` in a temporary worktree.
  - One run at a time, and not while a `dotnet test` is active (check with `pgrep -f "[d]otnet test"`).
  - Record both means for the PR body.
- [ ] **Step 7: Run** `dotnet build` with no new warnings, then the full disposable filter once more. Expected: PASS.
- [ ] **Step 8: Commit** `fix(find_disposable_misuse): count a hand-off only when every path releases the value` with body `Closes #658.` and one line noting that `LocalReturnedBeforeReassignment` is now reported, because the first value leaks when `flag` is false.
