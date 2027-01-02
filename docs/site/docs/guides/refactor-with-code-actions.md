---
title: Refactor with Code Actions
sidebar_position: 4
---

# Refactor with Code Actions

The built-in Roslyn refactorings are available through two generic tools: `get_code_actions` and `apply_code_action`. Actions that ask for their options in a dialog of the IDE, such as *Extract interface...*, *Generate overrides...* and *Change signature...*, are not listed, because there is no dialog here. Use the `change_signature` tool for the last one.

## 1. See available actions

```
Use get_code_actions for MyFile.cs at line 42
```

Returns all refactoring and fix suggestions at that location — extract method, implement interface, etc.

An item with `nestedActions` is a group, such as `Convert number` with `Convert to binary` and `Convert to hex`. A group cannot be applied itself: pass the title of one of its actions. When several groups have an action with that title, put the title of the group before it: `Introduce parameter for '5' > into new overload`.

## 2. Preview before applying

```
Use apply_code_action for MyFile.cs at line 42 with actionTitle="Extract method" and preview=true
```

Returns a diff without writing to disk. Review it before committing.

## 3. Apply the change

```
Use apply_code_action for MyFile.cs at line 42 with actionTitle="Extract method" and preview=false
```

Writes to disk. The `FileChangeTracker` picks up the change automatically.

When the solution loaded degraded, for example because a project is not restored, the edits can be incomplete. The preview then has a `warning`, and applying is refused. Fix the cause (often `dotnet restore`), run `rebuild_solution` and retry, or pass `force=true` to apply anyway.

## Common actions

| Goal | Title to use |
|------|-------------|
| Extract method | `Extract method` |
| Implement interface | `Implement interface` |
| Generate constructor | `Generate constructor 'Order(int id)'` |
| Add null checks | `Add null checks for all parameters` |
| Encapsulate field | `Encapsulate field: '_name' (and use property)` |
| Generate Equals/GetHashCode | `Generate Equals and GetHashCode` |

:::tip
Rename a type or member with `rename_symbol`.

Use `get_code_fixes` for diagnostic-driven fixes (e.g. "fix CS0246") and `get_code_actions` for general refactorings.
:::
