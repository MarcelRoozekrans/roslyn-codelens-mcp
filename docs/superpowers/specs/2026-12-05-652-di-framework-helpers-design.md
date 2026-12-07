# #652: more framework helpers in get_di_registrations

## Why

`get_di_registrations` answers "where is this type registered, and with what lifetime".
#646 taught it `AddHttpClient<T>`, `AddHostedService<T>` and `AddDbContext<T>`. The EF Core pool
and factory helpers and typed clients chained onto a named `AddHttpClient` are still missed, so a
context registered with `AddDbContextPool` looks unregistered.

## Goals

Report what the container really holds after these calls. The rules below were checked by
printing the service descriptors on EF Core 9.0.23 and 10.0.15 and Microsoft.Extensions.Http 9:

| Call | Rows |
|---|---|
| `AddDbContextPool<T>` | `T → T`, Scoped |
| `AddDbContextPool<TService, TImpl>` | `TService → TImpl` and `TImpl → TImpl`, Scoped |
| `AddDbContext<TService, TImpl>` | `TService → TImpl` and `TImpl → TImpl`, both at `contextLifetime` |
| `AddDbContextFactory<T>(…, lifetime)` | `IDbContextFactory<T> → IDbContextFactory<T>` at `lifetime` (default Singleton), and `T → T` at Scoped when `lifetime` is Singleton, otherwise at `lifetime` |
| `AddDbContextFactory<T, TFactory>(…, lifetime)` | the same two rows, with `TFactory` as the factory row's implementation |
| `AddPooledDbContextFactory<T>` | `IDbContextFactory<T> → IDbContextFactory<T>`, Singleton; from EF Core 10 also `T → T`, Scoped, read from the bound assembly's version |
| `….AddTypedClient<T>()` | `T → T`, Transient |
| `….AddTypedClient<TClient, TImpl>()` | `TClient → TImpl`, Transient |

A `lifetime` that is not a compile-time constant gives `(unresolved)` on both factory rows, as
`AddDbContext` does today.

## Non-goals

- A bare `AddHttpClient("name")` stays without a row (operator's decision, 2026-12-05). It registers
  no user type; the `HttpClient` and `IHttpClientFactory` plumbing it adds is added by every
  `AddHttpClient` overload.
- The client name is not reported; `DiRegistration` has no field for it.

## Approach

There's one sensible way: extend the framework helper table in `DiRegistrationScanner`, which
already checks that the method is bound to the `Microsoft.Extensions.DependencyInjection`
namespace, and let one call produce more than one row (`AddDbContextFactory`). A separate scanner
would repeat the binding and the namespace check.

## Calls made by the builder

- Single-type forms name the service as their own implementation, as `AddDbContext<T>` does. EF's
  real implementations (`DbContextFactory<T>`, a pooled factory lambda) are internal types and
  vary by version.
- The lifetime reader takes the parameter name (`contextLifetime` or `lifetime`) instead of
  hard-coding `contextLifetime`.
- A simple-name query compares against the type name without its generic arguments, so
  `IDbContextFactory` finds `Microsoft.EntityFrameworkCore.IDbContextFactory<Demo.AppDbContext>`.
  Today the last-dot split lands inside the type argument and those rows can't be found. The name is the segment after the last dot outside type arguments and tuples, and the type arguments must end the name, so `IRepo<Item>[]` is not an `IRepo`.

## Tests

Each table row gets a fact in `DiFrameworkRegistrationScannerTests`, plus: a non-constant factory
lifetime, a user-defined `AddTypedClient` that registers nothing, the bare named `AddHttpClient`
that stays empty, and a generic service found by its simple name.
