using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

// Usage: dotnet run -f net10.0|net11.0 [-- sqlite|sqlserver]
// Set SHOW_STACK=1 to print the stack trace of each failure.
var provider = args.FirstOrDefault() ?? "sqlite";
Console.WriteLine($"EF Core {typeof(DbContext).Assembly.GetName().Version} on .NET {Environment.Version}, provider: {provider}");

SqliteConnection? sqlite = null;
MsSqlContainer? container = null;
Action<DbContextOptionsBuilder> configure;
if (provider == "sqlserver")
{
    container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-CU11-ubuntu-24.04").Build();
    await container.StartAsync();
    var connectionString = container.GetConnectionString();
    configure = o => o.UseSqlServer(connectionString);
}
else
{
    sqlite = new SqliteConnection("DataSource=:memory:");
    sqlite.Open();
    configure = o => o.UseSqlite(sqlite);
}

var failures = 0;
try
{
    await using (var db = new HelpDeskContext(configure))
    {
        await db.Database.EnsureCreatedAsync();
        Seed(db);
        await db.SaveChangesAsync();
    }

    Console.WriteLine();
    Console.WriteLine("Failing on EF Core 11:");

    // 1. Minimal. An aggregate over a collection navigation (a correlated subquery), followed by an
    //    aggregate over a reference navigation (a join), in one grouped projection.
    await Run("1. minimal, grouped by a column", "Email: 2 with comments, 0 shipped | Web: 1 with comments, 1 shipped", async db =>
    {
        var rows = await db.Tickets
            .GroupBy(t => t.Channel)
            .Select(g => new
            {
                Channel = g.Key,
                WithComments = g.Count(t => t.Comments.Any()),
                Shipped = g.Count(t => t.Order!.Status == OrderStatus.Shipped),
            })
            .OrderBy(x => x.Channel)
            .ToListAsync();
        return string.Join(" | ", rows.Select(r => $"{r.Channel}: {r.WithComments} with comments, {r.Shipped} shipped"));
    });

    // 2. The same with a constant key, used to compute several counts in one round trip.
    await Run("2. minimal, constant key", "3 with comments, 1 shipped", async db =>
    {
        var row = await db.Tickets
            .GroupBy(_ => 1)
            .Select(g => new
            {
                WithComments = g.Count(t => t.Comments.Any()),
                Shipped = g.Count(t => t.Order!.Status == OrderStatus.Shipped),
            })
            .SingleAsync();
        return $"{row.WithComments} with comments, {row.Shipped} shipped";
    });

    // 3. No predicates at all: Sum over the subquery, then Max over the navigation.
    await Run("3. minimal, no predicates", "Email: 2 comments, max status - | Web: 1 comments, max status Shipped", async db =>
    {
        var rows = await db.Tickets
            .GroupBy(t => t.Channel)
            .Select(g => new
            {
                Channel = g.Key,
                Comments = g.Sum(t => t.Comments.Count()),
                MaxStatus = g.Max(t => (OrderStatus?)t.Order!.Status),
            })
            .OrderBy(x => x.Channel)
            .ToListAsync();
        return string.Join(" | ", rows.Select(r => $"{r.Channel}: {r.Comments} comments, max status {r.MaxStatus?.ToString() ?? "-"}"));
    });

    // 4. The real-world shape: project to flat values first, then group by a composite key and
    //    count with predicates, some of which read the subquery-derived bool.
    await Run("4. projection first, composite key", "Email/(none): 3 open, 1 answered, 0 shipped | Web/(none): 1 open, 1 answered, 1 shipped, 1 spam", async db =>
    {
        var rows = await db.Tickets
            .Select(t => new
            {
                t.Channel,
                OtherChannelName = t.Channel == Channel.Other ? t.OtherChannelName : null,
                Title = t.Title == "" ? null : t.Title,
                IsDuplicate = t.Resolution == Resolution.Duplicate,
                Answered = t.Comments.Any(c => c.IsReply),
                Shipped = t.OrderId != null && t.Order!.Status == OrderStatus.Shipped,
                t.IsArchived,
                t.Resolution,
            })
            .GroupBy(x => new { x.Channel, x.OtherChannelName, x.Title })
            .Select(g => new
            {
                g.Key.Channel,
                g.Key.Title,
                Open = g.Count(x => !x.IsDuplicate && !x.IsArchived),
                Answered = g.Count(x => !x.IsDuplicate && x.Answered),
                Shipped = g.Count(x => !x.IsDuplicate && x.Shipped),
                Spam = g.Count(x => x.IsArchived && x.Resolution == Resolution.Spam),
            })
            .OrderBy(x => x.Channel)
            .ToListAsync();
        return string.Join(" | ", rows.Select(r =>
            $"{r.Channel}/{r.Title ?? "(none)"}: {r.Open} open, {r.Answered} answered, {r.Shipped} shipped" + (r.Spam > 0 ? $", {r.Spam} spam" : "")));
    });

    // 5. The real-world shape with a constant key.
    await Run("5. projection first, constant key", "5 total, 2 answered, 1 shipped, 1 spam", async db =>
    {
        var row = await db.Tickets
            .Select(t => new
            {
                Answered = t.Comments.Any(c => c.IsReply),
                Shipped = t.OrderId != null && t.Order!.Status == OrderStatus.Shipped,
                t.IsArchived,
                t.Resolution,
            })
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Answered = g.Count(x => x.Answered),
                Shipped = g.Count(x => x.Shipped),
                Spam = g.Count(x => x.IsArchived && x.Resolution == Resolution.Spam),
            })
            .SingleAsync();
        return $"{row.Total} total, {row.Answered} answered, {row.Shipped} shipped, {row.Spam} spam";
    });

    Console.WriteLine();
    Console.WriteLine("Passing on both versions (workarounds):");

    // A. Same as 2, with the navigation aggregate first.
    await Run("A. navigation aggregate first", "3 with comments, 1 shipped", async db =>
    {
        var row = await db.Tickets
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Shipped = g.Count(t => t.Order!.Status == OrderStatus.Shipped),
                WithComments = g.Count(t => t.Comments.Any()),
            })
            .SingleAsync();
        return $"{row.WithComments} with comments, {row.Shipped} shipped";
    });

    // B. Same as 2, with Where(...).Count() in place of Count(predicate).
    await Run("B. Where(...).Count()", "3 with comments, 1 shipped", async db =>
    {
        var row = await db.Tickets
            .GroupBy(_ => 1)
            .Select(g => new
            {
                WithComments = g.Where(t => t.Comments.Any()).Count(),
                Shipped = g.Where(t => t.Order!.Status == OrderStatus.Shipped).Count(),
            })
            .SingleAsync();
        return $"{row.WithComments} with comments, {row.Shipped} shipped";
    });

    // C. Same as 2, with an explicit LeftJoin in place of the reference navigation.
    await Run("C. explicit LeftJoin", "3 with comments, 1 shipped", async db =>
    {
        var row = await db.Tickets
            .LeftJoin(db.Orders, t => t.OrderId, o => (int?)o.Id,
                (t, o) => new { HasComments = t.Comments.Any(), Shipped = o != null && o.Status == OrderStatus.Shipped })
            .GroupBy(_ => 1)
            .Select(g => new
            {
                WithComments = g.Count(x => x.HasComments),
                Shipped = g.Count(x => x.Shipped),
            })
            .SingleAsync();
        return $"{row.WithComments} with comments, {row.Shipped} shipped";
    });
}
finally
{
    sqlite?.Dispose();
    if (container is not null)
    {
        await container.DisposeAsync();
    }
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "All queries passed." : $"{failures} queries failed.");
return failures == 0 ? 0 : 1;

async Task Run(string name, string expected, Func<HelpDeskContext, Task<string>> query)
{
    await using var db = new HelpDeskContext(configure);
    try
    {
        var actual = await query(db);
        var ok = actual == expected;
        if (!ok)
        {
            failures++;
        }

        Console.WriteLine(ok ? $"  [PASS] {name}: {actual}" : $"  [WRONG] {name}: got '{actual}', expected '{expected}'");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"  [FAIL] {name}: {ex.GetType().FullName}: {ex.Message}");
        if (Environment.GetEnvironmentVariable("SHOW_STACK") == "1")
        {
            Console.WriteLine(ex.StackTrace);
        }
    }
}

static void Seed(HelpDeskContext db)
{
    var shipped = new Order { Status = OrderStatus.Shipped };
    db.Tickets.AddRange(
        new Ticket { Channel = Channel.Email, Comments = [new Comment { IsReply = true }] },
        new Ticket { Channel = Channel.Email, Comments = [new Comment { IsReply = false }] },
        new Ticket { Channel = Channel.Email },
        new Ticket { Channel = Channel.Web, Title = "", Order = shipped, Comments = [new Comment { IsReply = true }] },
        new Ticket { Channel = Channel.Web, IsArchived = true, Resolution = Resolution.Spam });
}

public enum Channel { Email, Web, Other }
public enum Resolution { Fixed, Duplicate, Spam }
public enum OrderStatus { Open, Shipped }

public class Ticket
{
    public int Id { get; set; }
    public Channel Channel { get; set; }
    public string? OtherChannelName { get; set; }
    public string? Title { get; set; }
    public bool IsArchived { get; set; }
    public Resolution? Resolution { get; set; }
    public int? OrderId { get; set; }
    public Order? Order { get; set; }
    public List<Comment> Comments { get; set; } = [];
}

public class Comment
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public bool IsReply { get; set; }
}

public class Order
{
    public int Id { get; set; }
    public OrderStatus Status { get; set; }
}

public class HelpDeskContext(Action<DbContextOptionsBuilder> configure) : DbContext
{
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) => configure(options);
}
