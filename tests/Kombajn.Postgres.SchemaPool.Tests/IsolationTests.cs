using System.Text.Json;
using Npgsql;

namespace Kombajn.Postgres.Tests;

[Collection("PostgreSQL")]
public sealed class IsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultsKeepTheSearchPathPrivateAndCredentialsOutOfTheLeaseReport()
    {
        await using var pool = KombajnSchemaPool.FromEnvironment();
        await using var lease = await pool.LeaseAsync(ct: Token);
        Assert.Equal(lease.SchemaName, lease.SearchPath);
        using var report = JsonDocument.Parse(JsonSerializer.Serialize(lease));
        Assert.False(report.RootElement.TryGetProperty("ConnectionString", out _));
        Assert.Equal(lease.SchemaName, report.RootElement.GetProperty("SchemaName").GetString());

        await using var connection = await lease.OpenConnectionAsync(Token);
        await using var cmd = new NpgsqlCommand("SELECT current_schemas(false)", connection);
        var actual = Assert.IsType<string[]>(await cmd.ExecuteScalarAsync(Token));
        Assert.Equal(lease.SchemaName, Assert.Single(actual));
    }

    [Fact]
    public async Task AnExternalViewBlocksCleanupAndRestoresObjectsDroppedEarlier()
    {
        await using var pool = KombajnSchemaPool.FromEnvironment();
        var owner = await pool.LeaseAsync(ct: Token);
        var other = await pool.LeaseAsync(ct: Token);
        var schema = owner.SchemaName;
        var readback = new NpgsqlConnectionStringBuilder(owner.GetConnectionString()) { Pooling = false };
        try
        {
            await using (var first = await owner.OpenConnectionAsync(Token))
            {
                await ExecuteAsync(first, "CREATE TABLE items (id integer PRIMARY KEY)", Token);
                await ExecuteAsync(first, "INSERT INTO items VALUES (7)", Token);
                await ExecuteAsync(first, "CREATE VIEW local_items AS SELECT id FROM items", Token);
            }

            await using (var second = await other.OpenConnectionAsync(Token))
            {
                await ExecuteAsync(second, $"CREATE VIEW other_items AS SELECT id FROM \"{schema}\".items", Token);
            }

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await owner.DisposeAsync());
            Assert.Contains("dependent object", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await owner.DisposeAsync()));
            Assert.Equal(schema, Assert.Single(pool.FailedCleanupSchemas));
            await using var observer = await other.OpenConnectionAsync(Token);
            Assert.Equal(7, await ScalarAsync(observer, "SELECT id FROM other_items"));
            Assert.Equal(7, await ScalarAsync(observer, $"SELECT id FROM \"{schema}\".local_items"));
        }
        finally
        {
            try
            {
                await other.DisposeAsync();
            }
            finally
            {
                if (!owner.IsDisposed)
                    await owner.DisposeAsync();
                else
                {
                    // A failed teardown keeps this test's schema intact. Remove only its known objects.
                    await using var cleanup = new NpgsqlConnection(readback.ConnectionString);
                    await cleanup.OpenAsync(CancellationToken.None);
                    await ExecuteAsync(cleanup, $"DROP VIEW IF EXISTS \"{schema}\".local_items RESTRICT", CancellationToken.None);
                    await ExecuteAsync(cleanup, $"DROP TABLE IF EXISTS \"{schema}\".items RESTRICT", CancellationToken.None);
                    await ExecuteAsync(cleanup, $"DROP SCHEMA IF EXISTS \"{schema}\" RESTRICT", CancellationToken.None);
                }
            }
        }

        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(schema, Assert.Single(pool.FailedCleanupSchemas));
        await AssertAbsentAsync(readback.ConnectionString, [schema, other.SchemaName]);
    }

    [Fact]
    public async Task DisposalOfOverlappingLeasesAndPoolWaitsForTeardown()
    {
        await using var pool = KombajnSchemaPool.FromEnvironment();
        var leases = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => pool.LeaseAsync(ct: Token).AsTask()));
        var schemas = leases.Select(lease => lease.SchemaName).ToArray();
        var cs = new NpgsqlConnectionStringBuilder(leases[0].GetConnectionString()) { Pooling = false };

        await Task.WhenAll(leases.Select(lease => lease.DisposeAsync().AsTask())
            .Append(pool.DisposeAsync().AsTask()).Append(pool.DisposeAsync().AsTask()))
            .WaitAsync(TimeSpan.FromSeconds(60), Token);

        Assert.Empty(pool.FailedCleanupSchemas);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.All(leases, lease => Assert.True(lease.IsDisposed));
        await AssertAbsentAsync(cs.ConnectionString, schemas);
    }

    private static async Task AssertAbsentAsync(string connectionString, string[] schemas)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync(Token);
        await using var check = new NpgsqlCommand(
            "SELECT count(*) FROM pg_catalog.pg_namespace WHERE nspname::text = ANY($1)", admin);
        check.Parameters.AddWithValue(schemas);
        Assert.Equal(0L, Assert.IsType<long>(await check.ExecuteScalarAsync(Token)));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        return Assert.IsType<int>(await cmd.ExecuteScalarAsync(Token));
    }
}
