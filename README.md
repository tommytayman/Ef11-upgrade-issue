# EF Core 11: GroupBy projection with a collection-navigation aggregate before a reference-navigation aggregate fails to translate

Reported as [dotnet/efcore#40074](https://github.com/dotnet/efcore/issues/40074).

A standalone console app reproducing a query translation regression in EF Core 11.0.1. The same queries translate and return correct results on EF Core 10.0.16.

## What fails

A `GroupBy(...).Select(...)` whose result selector contains:

1. an aggregate whose argument reads a **collection navigation** (so it translates to a correlated subquery), for example `g.Count(t => t.Comments.Any())` or `g.Sum(t => t.Comments.Count())`, and
2. **after it**, an aggregate whose argument reads a **reference navigation**, for example `g.Count(t => t.Order!.Status == OrderStatus.Shipped)` or `g.Max(t => t.Order!.Status)`.

```csharp
db.Tickets
    .GroupBy(_ => 1)
    .Select(g => new
    {
        WithComments = g.Count(t => t.Comments.Any()),                     // collection navigation
        Shipped = g.Count(t => t.Order!.Status == OrderStatus.Shipped),    // reference navigation
    })
    .SingleAsync();
```

- **Expected** (EF Core 10.0.16): `3 with comments, 1 shipped`.
- **Actual** (EF Core 11.0.1): `System.InvalidOperationException: The LINQ expression 'e' could not be translated.`

The exception is thrown while translating the collection-navigation subquery's correlation predicate (`TranslateAsSubquery` → `TranslateWhere` → `VisitParameter`).

## Ingredients

Found by removing one piece at a time:

| Ingredient | Needed? |
|---|---|
| `GroupBy` followed by a `Select` with aggregates over the group | Yes |
| At least two aggregates in the projection | Yes. One aggregate reading both navigations (`g.Count(t => t.Comments.Any() && t.Order!.Status == ...)`) passes |
| One aggregate reading a collection navigation (`Any()`, `Any(predicate)` or `Count()`) | Yes. Two collection-navigation aggregates without a reference navigation pass |
| A later aggregate reading a reference navigation | Yes. `t.OrderId != null` in its place, with no navigation, passes |
| The collection-navigation aggregate placed **before** the reference-navigation one | Yes. Swapping their order passes |
| Optional or required reference navigation | Either fails |
| Aggregate operator | Any: `Count(predicate)`, `Sum`, `Max` all fail |
| Predicates in the aggregates | No. `Sum(t => t.Comments.Count())` then `Max(t => t.Order!.Status)` fails |
| Key shape | Any: a column, a composite anonymous key and a constant key (`GroupBy(_ => 1)`) all fail |
| A `Select` projection before the `GroupBy` | No. Inline navigations in the aggregates fail as well |
| Sync or async execution | Both fail |
| Provider | SQLite and SQL Server both fail |

The program runs five failing shapes: three minimal ones, and two that match how the queries were first written (project to flat values, including a bool from `Comments.Any(...)` and a bool through `Order`, then group by a composite key or a constant key and count with predicates).

## Workarounds

All pass on both versions. Each is in the program as a passing control:

- **A. Put the reference-navigation aggregate first.** Order the members so that no collection-navigation aggregate comes before an aggregate that reads a reference navigation.
- **B. Use `g.Where(predicate).Count()` instead of `g.Count(predicate)`.**
- **C. Replace the reference navigation with an explicit `LeftJoin`** (.NET 10+ operator) before the `GroupBy`.

`g.Sum(x => cond ? 1 : 0)` is **not** a workaround: it fails the same way.

## Likely cause

EF Core 11 lifts GroupBy aggregates over reference navigations into a join before the `GROUP BY` ([dotnet/efcore#38668](https://github.com/dotnet/efcore/pull/38668), shipped in 11.0.0). Once one aggregate reads a reference navigation, `NavigationExpandingExpressionVisitor.TryLiftAggregatesOverNavigations` rebuilds **every** aggregate in the projection over the parent source. As its comment says, it expands every aggregate body on the parent first, in order, and only then generates the lambdas over the parent's final parameter.

That ordering seems to be the problem (this comes from reading the source, not from debugging it):

1. Expanding `t.Comments.Any()` turns the collection navigation into a correlated subquery. Its correlation predicate refers to the parent's **current** element parameter.
2. Expanding `t.Order!.Status` adds the `Order` join. That widens the parent's element shape and replaces its current parameter.
3. The first aggregate's lambda is generated over the new parameter, but the subquery inside it still refers to the old one. Translation reaches that unbound parameter: "The LINQ expression 'e' could not be translated".

With the reference-navigation aggregate first, the join is already in place when the subquery is built, so the query translates (workaround A). `g.Where(p).Count()` uses the group outside an aggregate the lift recognises, so the lift is skipped for the whole projection and EF Core 10's translation is used (workaround B). An explicit `LeftJoin` leaves no reference navigation to lift (workaround C).

## Not the same as #39690

[dotnet/efcore#39693](https://github.com/dotnet/efcore/pull/39693) (main) and its backport [#40016](https://github.com/dotnet/efcore/pull/40016) (release/11.0, merged 2026-12-17, for [#39690](https://github.com/dotnet/efcore/issues/39690)) fix navigation expansion for the part of a lifted projection that **isn't** an aggregate. Here every member of the projection is an aggregate. The aggregate-expansion loop described above is unchanged on release/11.0 (versioned 11.0.2) and keeps the same design on main as of 2026-12-19, so that fix is not expected to cover this.

11.0.1 (published 2026-12-08) is the newest EF Core 11 build available: servicing builds aren't published to nuget.org or to any public dnceng feed. To try a later 11.0.x, change the two `net11.0` package versions in `Repro.csproj` and run `dotnet run -f net11.0`.

## Versions

| | EF Core 10 | EF Core 11 |
|---|---|---|
| Target framework | `net10.0` | `net11.0` |
| Runtime | .NET 10.0.16 | .NET 11.0.1 |
| `Microsoft.EntityFrameworkCore.Sqlite` | 10.0.16 | 11.0.1 |
| `Microsoft.EntityFrameworkCore.SqlServer` | 10.0.16 | 11.0.1 |
| Result | All pass, correct counts | Queries 1–5 throw |

- .NET SDK used for both targets: 11.0.101. Also installed: 10.0.404, 10.0.405.
- `Testcontainers.MsSql` 4.17.0, image `mcr.microsoft.com/mssql/server:2025-CU11-ubuntu-24.04`. Only used for the SQL Server run.
- OS: Windows 11 Pro (10.0.26300), x64.

## Running it

SQLite in memory, no Docker needed:

```powershell
dotnet run -f net10.0
```

```powershell
dotnet run -f net11.0
```

SQL Server, in a throwaway container (needs Docker):

```powershell
dotnet run -f net10.0 -- sqlserver
```

```powershell
dotnet run -f net11.0 -- sqlserver
```

Set `SHOW_STACK=1` to print the stack trace for each failure. The exit code is 0 when every query passes and 1 otherwise.

### Output, `net10.0`, SQLite

```
EF Core 10.0.16.0 on .NET 10.0.16, provider: sqlite

Failing on EF Core 11:
  [PASS] 1. minimal, grouped by a column: Email: 2 with comments, 0 shipped | Web: 1 with comments, 1 shipped
  [PASS] 2. minimal, constant key: 3 with comments, 1 shipped
  [PASS] 3. minimal, no predicates: Email: 2 comments, max status - | Web: 1 comments, max status Shipped
  [PASS] 4. projection first, composite key: Email/(none): 3 open, 1 answered, 0 shipped | Web/(none): 1 open, 1 answered, 1 shipped, 1 spam
  [PASS] 5. projection first, constant key: 5 total, 2 answered, 1 shipped, 1 spam

Passing on both versions (workarounds):
  [PASS] A. navigation aggregate first: 3 with comments, 1 shipped
  [PASS] B. Where(...).Count(): 3 with comments, 1 shipped
  [PASS] C. explicit LeftJoin: 3 with comments, 1 shipped

All queries passed.
```

### Output, `net11.0`, SQLite

The message is shortened to "(same message)" after the first failure.

```
EF Core 11.0.1.0 on .NET 11.0.1, provider: sqlite

Failing on EF Core 11:
  [FAIL] 1. minimal, grouped by a column: System.InvalidOperationException: The LINQ expression 'e' could not be translated. Either rewrite the query in a form that can be translated, or switch to client evaluation explicitly by inserting a call to 'AsEnumerable', 'AsAsyncEnumerable', 'ToList', or 'ToListAsync'. See https://go.microsoft.com/fwlink/?linkid=2101038 for more information.
  [FAIL] 2. minimal, constant key: System.InvalidOperationException: The LINQ expression 'e' could not be translated. (same message)
  [FAIL] 3. minimal, no predicates: System.InvalidOperationException: The LINQ expression 'e' could not be translated. (same message)
  [FAIL] 4. projection first, composite key: System.InvalidOperationException: The LINQ expression 'e' could not be translated. (same message)
  [FAIL] 5. projection first, constant key: System.InvalidOperationException: The LINQ expression 'e' could not be translated. (same message)

Passing on both versions (workarounds):
  [PASS] A. navigation aggregate first: 3 with comments, 1 shipped
  [PASS] B. Where(...).Count(): 3 with comments, 1 shipped
  [PASS] C. explicit LeftJoin: 3 with comments, 1 shipped

5 queries failed.
```

The SQL Server runs print the same results on each version.

