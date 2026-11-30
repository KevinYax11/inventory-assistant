using Microsoft.Data.Sqlite;

namespace InventoryAssistant;

public sealed record StockRow(string Sku, string Product, string Branch, int Available, int Minimum, int Sold);
public sealed record StockSnapshot(IReadOnlyList<StockRow> Items);
public sealed record ChatContext(string? Sku, string? Branch, string? Kind = null, int? Days = null);
public sealed record ChatRequest(string? Message, ChatContext? Context);
public sealed record ChatReply(string Answer, ChatContext Context, IReadOnlyList<StockRow> Rows, int? Days, string Method);
internal enum QueryKind { Stock, LowStock, Sales }
internal sealed record Query(QueryKind Kind, string? Sku, string? Branch, int Days = 7);

public sealed class Inventory
{
    private readonly string connectionString;
    private readonly TimeProvider clock;

    public Inventory(string path, TimeProvider clock)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        this.clock = clock;
    }

    public async Task Initialize(CancellationToken ct = default)
    {
        await using var db = await Connect(ct);
        await using var schema = db.CreateCommand();
        schema.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS items (
              sku TEXT NOT NULL, product TEXT NOT NULL, branch TEXT NOT NULL,
              available INTEGER NOT NULL CHECK(available >= 0), minimum INTEGER NOT NULL CHECK(minimum >= 0),
              PRIMARY KEY (sku, branch));
            CREATE TABLE IF NOT EXISTS sales (
              sku TEXT NOT NULL, branch TEXT NOT NULL, day TEXT NOT NULL,
              units INTEGER NOT NULL CHECK(units > 0), PRIMARY KEY(sku, branch, day));
            CREATE TABLE IF NOT EXISTS seed (id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS webhook_events (
              id TEXT PRIMARY KEY, state TEXT NOT NULL, touched INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS response_budget (sent_at INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS response_budget_time ON response_budget(sent_at);
            CREATE TABLE IF NOT EXISTS conversations (
              sender TEXT PRIMARY KEY, sku TEXT, branch TEXT, touched INTEGER NOT NULL);
            """;
        await schema.ExecuteNonQueryAsync(ct);
        using var tx = db.BeginTransaction();
        await using var version = db.CreateCommand();
        version.Transaction = tx;
        version.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(await version.ExecuteScalarAsync(ct)) == 0)
        {
            await Run(db, tx, "ALTER TABLE conversations ADD COLUMN kind TEXT", ct);
            await Run(db, tx, "ALTER TABLE conversations ADD COLUMN days INTEGER", ct);
            await Run(db, tx, "PRAGMA user_version=1", ct);
        }
        if (await Run(db, tx, "INSERT OR IGNORE INTO seed VALUES(1)", ct) == 1)
        {
            var rows = new (string Sku, string Product, int Xela, int Toto, int Minimum, int SoldX, int SoldT)[]
            {
                ("FO-120", "Filtro de aceite", 8, 21, 10, 12, 9),
                ("FO-180", "Filtro de aceite reforzado", 17, 5, 8, 8, 14),
                ("AA-240", "Aceite 10W-40", 32, 18, 12, 22, 16),
                ("FA-310", "Filtro de aire", 4, 15, 7, 5, 8),
                ("BU-420", "Bujía de encendido", 28, 31, 10, 19, 21),
                ("FR-510", "Líquido de frenos", 0, 9, 6, 7, 11)
            };
            foreach (var row in rows)
            {
                foreach (var (branch, available, sold) in new[] { ("Xela", row.Xela, row.SoldX), ("Totonicapán", row.Toto, row.SoldT) })
                {
                    await Run(db, tx, "INSERT INTO items VALUES($sku,$product,$branch,$qty,$min)", ct,
                        ("$sku", row.Sku), ("$product", row.Product), ("$branch", branch), ("$qty", available), ("$min", row.Minimum));
                    await Run(db, tx, "INSERT INTO sales VALUES($sku,$branch,$day,$units)", ct,
                        ("$sku", row.Sku), ("$branch", branch), ("$day", Day(-2)), ("$units", sold));
                }
            }
        }
        tx.Commit();
    }

    public async Task<StockSnapshot> Snapshot(CancellationToken ct)
        => new(await Read(null, null, null, ct));

    internal Task<IReadOnlyList<StockRow>> Execute(Query query, CancellationToken ct)
        => Read(query.Sku, query.Branch, query, ct);

    private async Task<IReadOnlyList<StockRow>> Read(string? sku, string? branch, Query? query, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT i.sku,i.product,i.branch,i.available,i.minimum,COALESCE(SUM(s.units),0) AS sold
            FROM items i LEFT JOIN sales s ON s.sku=i.sku AND s.branch=i.branch AND s.day BETWEEN $start AND $end
            WHERE ($sku = '' OR i.sku=$sku) AND ($branch='' OR i.branch=$branch)
                AND ($low=0 OR i.available<i.minimum)
            GROUP BY i.sku,i.branch
            ORDER BY CASE WHEN $sales=1 THEN sold END DESC,i.product,i.branch
            """;
        cmd.Parameters.AddWithValue("$sku", sku ?? "");
        cmd.Parameters.AddWithValue("$branch", branch ?? "");
        cmd.Parameters.AddWithValue("$start", Day(1 - (query?.Days ?? 7)));
        cmd.Parameters.AddWithValue("$end", Day(0));
        cmd.Parameters.AddWithValue("$low", query?.Kind == QueryKind.LowStock ? 1 : 0);
        cmd.Parameters.AddWithValue("$sales", query?.Kind == QueryKind.Sales ? 1 : 0);
        var rows = new List<StockRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));
        return rows;
    }

    internal async Task<bool> ReserveResponse(int limit, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        using var tx = db.BeginTransaction();
        await Run(db, tx, "DELETE FROM response_budget WHERE sent_at < $cutoff", ct,
            ("$cutoff", Now() - 31 * 86400));
        var added = await Run(db, tx, """
            INSERT INTO response_budget SELECT $now WHERE (SELECT COUNT(*) FROM response_budget) < $limit
            """, ct, ("$now", Now()), ("$limit", limit));
        tx.Commit();
        return added == 1;
    }

    internal async Task<bool> Claim(string id, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        return await Run(db, null, """
            INSERT INTO webhook_events VALUES($id,'processing',$now)
            ON CONFLICT(id) DO UPDATE SET state='processing',touched=$now
            WHERE state='processing' AND touched < $cutoff
            """, ct, ("$id", id), ("$now", Now()), ("$cutoff", Now() - 300)) == 1;
    }

    internal async Task Finish(string id, string sender, ChatContext context, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        using var tx = db.BeginTransaction();
        await Run(db, tx, """
            INSERT INTO conversations(sender,sku,branch,touched,kind,days) VALUES($sender,$sku,$branch,$now,$kind,$days)
            ON CONFLICT(sender) DO UPDATE SET sku=$sku,branch=$branch,touched=$now,kind=$kind,days=$days
            """, ct, ("$sender", sender), ("$sku", context.Sku), ("$branch", context.Branch),
                ("$now", Now()), ("$kind", context.Kind), ("$days", context.Days));
        await Run(db, tx, "UPDATE webhook_events SET state='done',touched=$now WHERE id=$id", ct, ("$id", id), ("$now", Now()));
        await Run(db, tx, "DELETE FROM webhook_events WHERE touched < $cutoff", ct, ("$cutoff", Now() - 8 * 86400));
        await Run(db, tx, "DELETE FROM conversations WHERE touched < $cutoff", ct, ("$cutoff", Now() - 86400));
        tx.Commit();
    }

    internal async Task Release(string id, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        await Run(db, null, "DELETE FROM webhook_events WHERE id=$id AND state='processing'", ct, ("$id", id));
    }

    internal async Task<ChatContext?> Context(string sender, CancellationToken ct)
    {
        await using var db = await Connect(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT sku,branch,kind,days FROM conversations WHERE sender=$sender AND touched >= $cutoff";
        cmd.Parameters.AddWithValue("$sender", sender);
        cmd.Parameters.AddWithValue("$cutoff", Now() - 86400);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                  reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3))
            : null;
    }

    private string Day(int offset) => clock.GetUtcNow().AddHours(-6).AddDays(offset).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private long Now() => clock.GetUtcNow().ToUnixTimeSeconds();

    private async Task<SqliteConnection> Connect(CancellationToken ct)
    {
        var db = new SqliteConnection(connectionString);
        try { await db.OpenAsync(ct); return db; }
        catch { await db.DisposeAsync(); throw; }
    }

    private static async Task<int> Run(SqliteConnection db, SqliteTransaction? tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] args)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
