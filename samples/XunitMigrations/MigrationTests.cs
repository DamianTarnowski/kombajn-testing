using Kombajn.Postgres;
using Npgsql;
using Xunit;

namespace XunitMigrations;

public sealed class MigrationTests
{
    [Fact]
    public async Task Two_upgrades_keep_their_own_original_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pool = KombajnSchemaPool.FromEnvironment();

        // Both schemas stay live until the second read. Each connection resolves "invoices" locally.
        var schemas = await pool.RunInSchemaAsync(async (left, token) =>
            await pool.RunInSchemaAsync(async (right, inner) =>
            {
                Assert.NotEqual(left.SchemaName, right.SchemaName);
                await using var a = await left.OpenConnectionAsync(inner);
                await using var b = await right.OpenConnectionAsync(inner);

                await Task.WhenAll(CreateOldTableAsync(a, 17, inner), CreateOldTableAsync(b, 29, inner));
                await Task.WhenAll(UpgradeAsync(a, inner), UpgradeAsync(b, inner));
                await ExecuteAsync(a, "UPDATE invoices SET paid = true WHERE id = 1", inner);

                // The same key has a different amount and payment state in the other schema.
                Assert.Equal((17, true), await ReadAsync(a, inner));
                Assert.Equal((29, false), await ReadAsync(b, inner));
                return new[] { left.SchemaName, right.SchemaName };
            }, token), ct);

        await AssertReleasedAsync(pool, schemas, ct);
    }

    [Fact]
    public async Task A_failed_insert_releases_its_schema()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pool = KombajnSchemaPool.FromEnvironment();
        string? schema = null;

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            pool.RunInSchemaAsync(async (lease, token) =>
            {
                schema = lease.SchemaName;
                await using var connection = await lease.OpenConnectionAsync(token);
                await CreateOldTableAsync(connection, 17, token);
                await ExecuteAsync(connection, "INSERT INTO invoices VALUES (1, 29)", token);
            }, ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.NotNull(schema);
        Assert.Equal(schema, error.SchemaName);
        Assert.Equal("invoices_pkey", error.ConstraintName);
        await AssertReleasedAsync(pool, [schema], ct);
    }

    private static async Task CreateOldTableAsync(NpgsqlConnection connection, int amount, CancellationToken ct)
    {
        await ExecuteAsync(connection, "CREATE TABLE invoices (id integer PRIMARY KEY, amount integer NOT NULL)", ct);
        await using var insert = new NpgsqlCommand("INSERT INTO invoices VALUES (1, $1)", connection);
        insert.Parameters.AddWithValue(amount);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static Task UpgradeAsync(NpgsqlConnection connection, CancellationToken ct) =>
        ExecuteAsync(connection, "ALTER TABLE invoices ADD COLUMN paid boolean NOT NULL DEFAULT false", ct);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(int Amount, bool Paid)> ReadAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT amount, paid FROM invoices WHERE id = 1", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetInt32(0), reader.GetBoolean(1));
    }

    private static async Task AssertReleasedAsync(KombajnSchemaPool pool, string[] names, CancellationToken ct)
    {
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Empty(pool.FailedCleanupSchemas);

        // A separate connection checks the PostgreSQL catalog after the callbacks have returned.
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable(KombajnSchemaPool.DefaultConnectionEnvVar)!) { Pooling = false };
        await using var observer = new NpgsqlConnection(settings.ConnectionString);
        await observer.OpenAsync(ct);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_namespace WHERE nspname = ANY($1)", observer);
        count.Parameters.AddWithValue(names);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(ct))!);
    }
}
