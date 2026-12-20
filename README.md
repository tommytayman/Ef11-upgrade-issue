# EF Core 11: GroupBy projection with a collection-navigation aggregate before a reference-navigation aggregate fails to translate

Reported as [dotnet/efcore#40074](https://github.com/dotnet/efcore/issues/40074).

A standalone console app showing a query that works on EF Core 10.0.16 and fails on EF Core 11.0.1.

## What fails

```csharp
var rows = db.Tickets
    .GroupBy(t => t.Channel)
    .Select(g => new
    {
        Channel = g.Key,
        WithComments = g.Count(t => t.Comments.Any()),                   // Comments is a collection navigation
        Shipped = g.Count(t => t.Order!.Status == OrderStatus.Shipped),  // Order is a reference navigation
    })
    .OrderBy(x => x.Channel)
    .ToList();
```

- **EF Core 10.0.16:** `Email: 2 with comments, 0 shipped` and `Web: 1 with comments, 1 shipped`.
- **EF Core 11.0.1:** `System.InvalidOperationException: The LINQ expression 'e' could not be translated.`

It fails the same way on SQLite and SQL Server. If the two counts are swapped, so the one reading `Order` comes first, it works on 11.0.1.

The program runs this query and four variations of it, all of which fail on 11.0.1. Two of the variations match how we first wrote it: a flat projection first, then a composite key or a constant key, and counts with predicates. It also runs three workarounds that work on both versions:

- **A.** Put the count that reads the reference navigation first.
- **B.** Use `g.Where(predicate).Count()` instead of `g.Count(predicate)`.
- **C.** Replace the reference navigation with an explicit `LeftJoin` before the `GroupBy`.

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

