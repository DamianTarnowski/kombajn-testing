using Npgsql;

namespace Kombajn.Postgres.Tests;

[Trait("Category", "SchemaPool")]
[Collection("PostgreSQL")]
public sealed class KombajnSchemaPoolTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> RequireTestConnectionStringAsync()
    {
        var cs = Environment.GetEnvironmentVariable(KombajnSchemaPool.DefaultConnectionEnvVar);
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException(
                "Set KOMBAJN_TEST_PG to a connection string for an empty, local PostgreSQL test database.");
        // Validate the target before any test creates a fixture using its own connection.
        await using var validation = KombajnSchemaPool.FromConnectionString(cs);
        return cs;
    }

    [Fact]
    public void GuardRejectsUnsafeTargetsOptionsPrefixAndDoesNotLeakSecret()
    {
        var secret = Guid.NewGuid().ToString("N");

        var badTargets = new[]
        {
            $"Host=127.0.0.1;Database=postgres;Username=u;Password={secret}",
            $"Host=127.0.0.1;Database=template0;Username=u;Password={secret}",
            $"Host=127.0.0.1;Database=template1;Username=u;Password={secret}",
            $"Host=127.0.0.1;Database=orders;Username=u;Password={secret}",
            $"Host=prod.example.com;Database=kombajn_test;Username=u;Password={secret}",
            $"Host=localhost.evil.com;Database=kombajn_test;Username=u;Password={secret}",
            $"Host=127.0.0.1,evil.com;Database=kombajn_test;Username=u;Password={secret}",
            $"Host=127.0.0.1;Database=kombajn_test;Username=u;Password={secret};Options=-c search_path=public",
        };
        foreach (var bad in badTargets)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => KombajnSchemaPool.FromConnectionString(bad));
            Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        }

        var syntaxEx = Assert.Throws<ArgumentException>(() =>
            KombajnSchemaPool.FromConnectionString($"Host=127.0.0.1;Port=notanumber;Database=kombajn_test;Password={secret}"));
        Assert.DoesNotContain(secret, syntaxEx.Message, StringComparison.Ordinal);

        // Both a trailing newline and the reserved pg_ prefix must be rejected.
        foreach (var badPrefix in new[] { "pg_bad", "abc\n", "A_bad", "x" })
        {
            Assert.Throws<ArgumentException>(() =>
                KombajnSchemaPool.FromConnectionString(
                    $"Host=127.0.0.1;Database=kombajn_test;Username=u;Password={secret}",
                    new KombajnSchemaPoolOptions { SchemaPrefix = badPrefix }));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KombajnSchemaPool.FromConnectionString(
                $"Host=127.0.0.1;Database=kombajn_test;Username=u;Password={secret}",
                new KombajnSchemaPoolOptions { MaxConcurrentLeases = 0 }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KombajnSchemaPool.FromConnectionString(
                $"Host=127.0.0.1;Database=kombajn_test;Username=u;Password={secret}",
                new KombajnSchemaPoolOptions { MaxDataSourcesPerLease = 0 }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KombajnSchemaPool.FromConnectionString(
                $"Host=127.0.0.1;Database=kombajn_test;Username=u;Password={secret}",
                new KombajnSchemaPoolOptions { MaxConcurrentAdminOperations = 0 }));

        Assert.Throws<InvalidOperationException>(() =>
            KombajnSchemaPool.FromEnvironment("KOMBAJN_NONEXISTENT_SCHEMA_POOL_ENV_VAR"));

        var ipv6Pool = KombajnSchemaPool.FromConnectionString($"Host=[::1];Database=kombajn_test;Username=u;Password={secret}");
        Assert.DoesNotContain(secret, ipv6Pool.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password=", ipv6Pool.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EightConcurrentLeasesIsolateTablesAndDropSchemasOnDispose()
    {
        var cs = await RequireTestConnectionStringAsync();
        await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
        {
            SchemaPrefix = "kombajn_sp",
            MaxConcurrentLeases = 16,
        });

        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => pool.LeaseAsync(ct: Token).AsTask()));
        var schemas = leases.Select(l => l.SchemaName).ToArray();

        try
        {
            Assert.Equal(8, schemas.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(8, pool.ActiveLeaseCount);
            Assert.Equal(8, pool.TotalLeasesCreated);

            await Task.WhenAll(leases.Select((lease, idx) => WriteAndVerifyAsync(lease, 100 + idx)));

            for (var i = 0; i < leases.Length; i++)
            {
                await using var conn = await leases[i].OpenConnectionAsync(Token);
                Assert.Equal(100 + i, await ScalarIntAsync(conn, "SELECT val FROM items"));
            }
        }
        finally
        {
            await Task.WhenAll(leases.Select(l => l.DisposeAsync().AsTask()));
        }

        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.All(leases, l => Assert.True(l.IsDisposed));
        await leases[0].DisposeAsync(); // Disposal is idempotent.
        Assert.Throws<ObjectDisposedException>(() => _ = leases[0].GetConnectionString());
        Assert.Throws<ObjectDisposedException>(() => leases[0].CreateDataSource());

        foreach (var schema in schemas)
            Assert.False(await SchemaExistsAsync(cs, schema));
    }

    [Fact]
    public async Task InitializerDataSourceCleanupLimitAndPoolDisposeWorkEndToEnd()
    {
        var cs = await RequireTestConnectionStringAsync();
        string leasedSchema;
        string leakedSchema;

        await using (var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
        {
            MaxConcurrentLeases = 1,
        }))
        {
            var initialized = await pool.LeaseAsync(async (conn, schema, ct) =>
            {
                await using var cmd = new NpgsqlCommand(
                    "CREATE TABLE seed_rows (id int PRIMARY KEY, note text NOT NULL); INSERT INTO seed_rows VALUES (1, @s);",
                    conn);
                cmd.Parameters.AddWithValue("s", schema);
                await cmd.ExecuteNonQueryAsync(ct);
            }, Token);

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await pool.LeaseAsync(ct: Token));

            leasedSchema = initialized.SchemaName;
            var ds = initialized.CreateDataSource();
            await using (var cmd = ds.CreateCommand("SELECT note FROM seed_rows WHERE id = 1"))
            {
                Assert.Equal(leasedSchema, (string)(await cmd.ExecuteScalarAsync(Token))!);
            }

            await initialized.DisposeAsync();
            Assert.False(await SchemaExistsAsync(cs, leasedSchema));

            // Releasing a lease frees the only available slot.
            var unclosed = await pool.LeaseAsync(ct: Token);
            leakedSchema = unclosed.SchemaName;
            Assert.True(await SchemaExistsAsync(cs, leakedSchema));
            Assert.Equal(1, pool.ActiveLeaseCount);
        }

        Assert.False(await SchemaExistsAsync(cs, leakedSchema));
    }

    [Fact]
    public async Task FailedAndCancelledInitializerCleanUpCreatedSchemaWithoutLeak()
    {
        var cs = await RequireTestConnectionStringAsync();
        await using var pool = KombajnSchemaPool.FromConnectionString(cs);
        string? failedSchema = null;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await pool.LeaseAsync((_, schema, _) =>
            {
                failedSchema = schema;
                throw new InvalidOperationException("migration failed");
            }, Token);
        });
        Assert.Contains("migration failed", ex.Message);
        Assert.NotNull(failedSchema);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.False(await SchemaExistsAsync(cs, failedSchema!));

        // Cancelled initialization also has to remove the newly created schema.
        string? cancelledSchema = null;
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await pool.LeaseAsync(async (_, schema, ct) =>
            {
                cancelledSchema = schema;
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }, cts.Token);
        });
        Assert.NotNull(cancelledSchema);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.False(await SchemaExistsAsync(cs, cancelledSchema!));
    }

    [Fact]
    public async Task RestrictTeardownStrictSearchPathAndTamperedMarkerProtectionWork()
    {
        var cs = await RequireTestConnectionStringAsync();
        await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
        {
            SchemaPrefix = "kombajn_strict",
            IncludePublicInSearchPath = false,
        });

        var lease = await pool.LeaseAsync(async (conn, _, ct) =>
        {
            await using var ddl = new NpgsqlCommand(
                "CREATE TABLE parent_t (id int PRIMARY KEY); "
                + "CREATE TABLE child_t (id int PRIMARY KEY, parent_id int REFERENCES parent_t(id));",
                conn);
            await ddl.ExecuteNonQueryAsync(ct);
        }, Token);
        var schema = lease.SchemaName;

        try
        {
            Assert.Equal(schema, lease.SearchPath);
            await using var conn = await lease.OpenConnectionAsync(Token);
            await using var check = new NpgsqlCommand("SELECT current_schemas(false)", conn);
            var schemas = (string[])(await check.ExecuteScalarAsync(Token))!;
            Assert.DoesNotContain("public", schemas);
            Assert.Contains(schema, schemas);
        }
        finally
        {
            await lease.DisposeAsync();
        }
        Assert.False(await SchemaExistsAsync(cs, schema));

        // Changing the ownership marker must prevent teardown.
        var tampered = await pool.LeaseAsync(ct: Token);
        var tamperedSchema = tampered.SchemaName;
        await using (var tamper = new NpgsqlConnection(cs))
        {
            await tamper.OpenAsync(Token);
            await using var cmd = new NpgsqlCommand($"COMMENT ON SCHEMA \"{tamperedSchema}\" IS 'foreign-owner';", tamper);
            await cmd.ExecuteNonQueryAsync(Token);
        }
        try
        {
            var err = await Assert.ThrowsAsync<InvalidOperationException>(async () => await tampered.DisposeAsync());
            Assert.Contains("marker", err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(await SchemaExistsAsync(cs, tamperedSchema));
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(cs);
            await cleanup.OpenAsync(Token);
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{tamperedSchema}\" RESTRICT;", cleanup);
            await drop.ExecuteNonQueryAsync(Token);
        }
    }

    [Fact]
    public async Task CreateDataSourceWithBuilderSupportsCustomConfigAndBlocksGuardBypass()
    {
        var cs = await RequireTestConnectionStringAsync();
        await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
        {
            SchemaPrefix = "kombajn_ds",
            MaxDataSourcesPerLease = 4,
            MaxPoolSizePerLease = 8,
        });

        await using var lease = await pool.LeaseAsync(ct: Token);
        var schema = lease.SchemaName;

        Assert.Throws<ArgumentNullException>(() => lease.CreateDataSource(null!));

        // Data source configuration must leave the lease settings intact.
        Action<NpgsqlDataSourceBuilder>[] bypassAttempts =
        [
            b => b.ConnectionStringBuilder.Database = "postgres",
            b => b.ConnectionStringBuilder.Host = "evil.example.com",
            b => b.ConnectionStringBuilder.Port = 5439,
            b => b.ConnectionStringBuilder.Username = "other_user",
            b => b.ConnectionStringBuilder.Password = "changed_password",
            b => b.ConnectionStringBuilder.SearchPath = "public",
            b => b.ConnectionStringBuilder.ApplicationName = "hijacked",
            b => b.ConnectionStringBuilder.Options = "-c search_path=public",
            b => b.ConnectionStringBuilder.PersistSecurityInfo = true,
            b => b.ConnectionStringBuilder.IncludeErrorDetail = true,
            b => b.ConnectionStringBuilder.LogParameters = true,
            b => b.ConnectionStringBuilder.IncludeFailedBatchedCommand = true,
            b => b.ConnectionStringBuilder.MaxPoolSize = 9,
            b => b.ConnectionStringBuilder.MaxPoolSize = 0,
            b => b.ConnectionStringBuilder.SslMode = SslMode.Require,
            b => b.ConnectionStringBuilder.Pooling = false,
            b => b.ConnectionStringBuilder.MinPoolSize = 2,
            b => b.ConnectionStringBuilder.TargetSessionAttributes = "read-only",
            b => b.ConnectionStringBuilder.Timezone = "UTC",
        ];
        foreach (var attempt in bypassAttempts)
        {
            var bypassEx = Assert.Throws<InvalidOperationException>(() => lease.CreateDataSource(attempt));
            Assert.DoesNotContain("changed_password", bypassEx.Message, StringComparison.Ordinal);
        }

        if (new NpgsqlConnectionStringBuilder().ContainsKey("Multiplexing"))
        {
            Assert.Throws<InvalidOperationException>(() =>
                lease.CreateDataSource(b => b.ConnectionStringBuilder["Multiplexing"] = true));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => KombajnSchemaPool.FromConnectionString(
                "Host=localhost;Database=test_local;Multiplexing=true"));
        }

        var ds = lease.CreateDataSource(b =>
        {
            b.EnableDynamicJson();
            b.ConnectionStringBuilder.CommandTimeout = 15;
            b.ConnectionStringBuilder.MaxPoolSize = 4;
        });

        await using (var cmd = ds.CreateCommand(
            "CREATE TABLE payloads (id int PRIMARY KEY, body jsonb NOT NULL); "
            + "INSERT INTO payloads VALUES (1, '{\"ok\":true}'::jsonb); "
            + "SELECT body->>'ok' FROM payloads WHERE id = 1;"))
        {
            Assert.Equal("true", (string)(await cmd.ExecuteScalarAsync(Token))!);
        }

        // All four registered sources count against the configured limit.
        _ = lease.CreateDataSource();
        _ = lease.CreateDataSource();
        _ = lease.CreateDataSource();
        Assert.Throws<InvalidOperationException>(() => lease.CreateDataSource());
        Assert.Throws<InvalidOperationException>(() => lease.CreateDataSource(b => b.EnableDynamicJson()));

        await lease.DisposeAsync();
        Assert.False(await SchemaExistsAsync(cs, schema));
        Assert.Throws<ObjectDisposedException>(() => lease.CreateDataSource(b => b.EnableDynamicJson()));
    }

    [Fact]
    public async Task SimulatedEfCoreMigrationsHistoryIsolationAndSchemaInspectionEdgeCasesWork()
    {
        var cs = await RequireTestConnectionStringAsync();
        var historyTable = $"__ef_hist_{Guid.NewGuid().ToString("N")[..12]}";
        var quotedHistoryTable = $"hist\"quote_{Guid.NewGuid().ToString("N")[..8]}";

        // An existing table with the same name in public must never be reported as a lease migration.
        await using (var setup = new NpgsqlConnection(cs))
        {
            await setup.OpenAsync(Token);
            await using var cmd = new NpgsqlCommand(
                $"CREATE TABLE public.\"{historyTable}\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL); "
                + $"INSERT INTO public.\"{historyTable}\" VALUES ('20260101_PublicTemplateOnly', '11.0.0');",
                setup);
            await cmd.ExecuteNonQueryAsync(Token);
        }

        try
        {
            await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
            {
                SchemaPrefix = "kombajn_ef",
                IncludePublicInSearchPath = true,
            });

            await using var leaseA = await pool.LeaseWithAsync(async (lease, ct) =>
            {
                Assert.Equal(lease.SchemaName, lease.MigrationsHistorySchema);
                Assert.Equal("__EFMigrationsHistory", KombajnSchemaLease.DefaultMigrationsHistoryTable);

                var before = await lease.InspectSchemaAsync(historyTable, ct);
                Assert.Equal(lease.SchemaName, before.SchemaName);
                Assert.False(before.HasMigrationsHistoryTable);
                Assert.Empty(before.Tables);
                Assert.Empty(before.AppliedMigrations);

                var ds = lease.CreateDataSource(b => b.EnableDynamicJson());
                await using var cmd = ds.CreateCommand(
                    $"CREATE TABLE \"{lease.MigrationsHistorySchema}\".\"{historyTable}\" "
                    + "(\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL); "
                    + $"INSERT INTO \"{lease.MigrationsHistorySchema}\".\"{historyTable}\" VALUES "
                    + "('20261130_002_Invoices', '11.0.0'), ('20261130_001_Init', '11.0.0'); "
                    + "CREATE SEQUENCE invoice_seq; "
                    + "CREATE TABLE invoices (id int PRIMARY KEY DEFAULT nextval('invoice_seq'), total numeric(12,2) NOT NULL); "
                    + "CREATE VIEW v_invoices AS SELECT id, total FROM invoices; "
                    // Exercise an identifier with a quote and a non-text migration ID.
                    + $"CREATE TABLE \"{lease.MigrationsHistorySchema}\".\"{quotedHistoryTable.Replace("\"", "\"\"", StringComparison.Ordinal)}\" "
                    + "(\"MigrationId\" int PRIMARY KEY); "
                    + $"INSERT INTO \"{lease.MigrationsHistorySchema}\".\"{quotedHistoryTable.Replace("\"", "\"\"", StringComparison.Ordinal)}\" VALUES (20), (3);");
                await cmd.ExecuteNonQueryAsync(ct);
            }, Token);

            var infoA = await leaseA.InspectSchemaAsync(historyTable, Token);
            Assert.True(infoA.HasMigrationsHistoryTable);
            Assert.Equal(["20261130_001_Init", "20261130_002_Invoices"], infoA.AppliedMigrations);
            Assert.Contains("invoices", infoA.Tables);
            Assert.Contains(historyTable, infoA.Tables);
            Assert.Contains("v_invoices", infoA.Views);
            Assert.Contains("invoice_seq", infoA.Sequences);

            var infoQuoted = await leaseA.InspectSchemaAsync(quotedHistoryTable, Token);
            Assert.True(infoQuoted.HasMigrationsHistoryTable);
            Assert.Equal(["20", "3"], infoQuoted.AppliedMigrations);

            await using var leaseB = await pool.LeaseWithAsync(async (lease, ct) =>
            {
                await using var conn = await lease.OpenConnectionAsync(ct);
                await using var cmd = new NpgsqlCommand(
                    $"CREATE TABLE \"{lease.MigrationsHistorySchema}\".\"{historyTable}\" "
                    + "(\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL); "
                    + $"INSERT INTO \"{lease.MigrationsHistorySchema}\".\"{historyTable}\" VALUES ('20261130_001_Init', '11.0.0');",
                    conn);
                await cmd.ExecuteNonQueryAsync(ct);
            }, Token);

            var infoB = await leaseB.InspectSchemaAsync(historyTable, Token);
            Assert.True(infoB.HasMigrationsHistoryTable);
            Assert.Equal(["20261130_001_Init"], infoB.AppliedMigrations);
            Assert.DoesNotContain("invoices", infoB.Tables);

            foreach (var badName in new[] { "", " __EF ", "bad\0name", "bad\u0085name", "bad\uD800name", new string('a', 64) })
            {
                var argEx = await Assert.ThrowsAsync<ArgumentException>(async () => await leaseA.InspectSchemaAsync(badName, Token));
                Assert.Equal("migrationsHistoryTable", argEx.ParamName);
            }

            // The inspection may finish or observe disposal.
            var disposeRaceLease = await pool.LeaseAsync(ct: Token);
            var disposeRaceSchema = disposeRaceLease.SchemaName;
            var inspectTask = disposeRaceLease.InspectSchemaAsync(ct: Token).AsTask();
            var disposeTask = disposeRaceLease.DisposeAsync().AsTask();
            await disposeTask;
            try
            {
                _ = await inspectTask;
            }
            catch (ObjectDisposedException)
            {
                // The lease was disposed before the read finished.
            }
            Assert.False(await SchemaExistsAsync(cs, disposeRaceSchema));

            string? prematureSchema = null;
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            {
                await pool.LeaseWithAsync(async (lease, _) =>
                {
                    prematureSchema = lease.SchemaName;
                    await lease.DisposeAsync();
                }, Token);
            });
            Assert.NotNull(prematureSchema);
            Assert.False(await SchemaExistsAsync(cs, prematureSchema!));

            // Disposing the pool from its own initializer would wait on the caller.
            string? selfDisposeSchema = null;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await pool.LeaseWithAsync(async (lease, _) =>
                {
                    selfDisposeSchema = lease.SchemaName;
                    await pool.DisposeAsync();
                }, Token);
            });
            Assert.NotNull(selfDisposeSchema);
            Assert.False(await SchemaExistsAsync(cs, selfDisposeSchema!));
            Assert.False(pool.IsDisposed);
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(cs);
            await cleanup.OpenAsync(Token);
            await using var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS public.\"{historyTable}\";", cleanup);
            await drop.ExecuteNonQueryAsync(Token);
        }
    }

    [Fact]
    public async Task RunInSchemaAsyncExecutesCleansUpAndPreservesBothExceptions()
    {
        var cs = await RequireTestConnectionStringAsync();
        await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
        {
            SchemaPrefix = "kombajn_run",
        });

        string? usedSchema = null;
        var sum = await pool.RunInSchemaAsync(async (lease, ct) =>
        {
            usedSchema = lease.SchemaName;
            await using var conn = await lease.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "CREATE TABLE nums (n int NOT NULL); INSERT INTO nums VALUES (19), (23); SELECT sum(n) FROM nums;",
                conn);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }, Token);

        Assert.Equal(42, sum);
        Assert.NotNull(usedSchema);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.False(await SchemaExistsAsync(cs, usedSchema!));

        string? failedSchema = null;
        var err = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await pool.RunInSchemaAsync((lease, _) =>
            {
                failedSchema = lease.SchemaName;
                throw new InvalidOperationException("application failure");
            }, Token);
        });
        Assert.Contains("application failure", err.Message);
        Assert.False(await SchemaExistsAsync(cs, failedSchema!));

        // When both the operation and cleanup fail, retain both errors.
        string? tamperedSchema = null;
        try
        {
            var agg = await Assert.ThrowsAsync<AggregateException>(async () =>
            {
                await pool.RunInSchemaAsync(async (lease, ct) =>
                {
                    tamperedSchema = lease.SchemaName;
                    await using var conn = new NpgsqlConnection(cs);
                    await conn.OpenAsync(ct);
                    await using var cmd = new NpgsqlCommand(
                        $"COMMENT ON SCHEMA \"{tamperedSchema}\" IS 'foreign-tamper';",
                        conn);
                    await cmd.ExecuteNonQueryAsync(ct);
                    throw new InvalidOperationException("original application failure");
                }, Token);
            });
            var flat = agg.Flatten().InnerExceptions;
            Assert.Contains(flat, e => e.Message.Contains("original application failure", StringComparison.Ordinal));
            Assert.Contains(flat, e => e.Message.Contains("marker", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (tamperedSchema is not null)
            {
                await using var cleanup = new NpgsqlConnection(cs);
                await cleanup.OpenAsync(Token);
                await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{tamperedSchema}\" RESTRICT;", cleanup);
                await drop.ExecuteNonQueryAsync(Token);
            }
        }
    }

    [Fact]
    public async Task SixteenWayConcurrentStressWithRestrictAndAdminThrottleLeavesZeroLeaks()
    {
        var cs = await RequireTestConnectionStringAsync();
        var uniquePrefix = $"kstr_{Guid.NewGuid().ToString("N")[..8]}";
        var maxObservedAdminBackends = 0;

        {
            await using var pool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
            {
                SchemaPrefix = uniquePrefix,
                MaxConcurrentLeases = 16,
                MaxPoolSizePerLease = 1,
                MaxConcurrentAdminOperations = 2,
            });

            // Sample actual PostgreSQL backends while the workers are running.
            using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var monitorTask = Task.Run(async () =>
            {
                await using var probe = new NpgsqlConnection(cs);
                await probe.OpenAsync(monitorCts.Token);
                await using var cmd = new NpgsqlCommand(
                    "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'kombajn_schema_pool_admin'",
                    probe);
                while (!monitorCts.IsCancellationRequested)
                {
                    var active = Convert.ToInt32(await cmd.ExecuteScalarAsync(monitorCts.Token));
                    int current;
                    do
                    {
                        current = Volatile.Read(ref maxObservedAdminBackends);
                        if (active <= current)
                            break;
                    }
                    while (Interlocked.CompareExchange(ref maxObservedAdminBackends, active, current) != current);
                    await Task.Delay(5, monitorCts.Token);
                }
            }, monitorCts.Token);

            try
            {
                var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(idx =>
                    pool.RunInSchemaAsync(async (lease, ct) =>
                    {
                        var ds = lease.CreateDataSource(b => b.ConnectionStringBuilder.MaxPoolSize = 1);
                        await using (var setup = ds.CreateCommand(
                            $"CREATE TABLE \"{lease.MigrationsHistorySchema}\".\"__EFMigrationsHistory\" "
                            + "(\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL); "
                            + $"INSERT INTO \"{lease.MigrationsHistorySchema}\".\"__EFMigrationsHistory\" VALUES ('20261130_Stress_{idx:D2}', '11.0.0'); "
                            + "CREATE TABLE owners (id int PRIMARY KEY); "
                            + "CREATE TABLE entries (id int PRIMARY KEY, owner_id int NOT NULL REFERENCES owners(id), marker int NOT NULL); "
                            + "INSERT INTO owners VALUES (1); "
                            + "INSERT INTO entries VALUES (1, 1, @m);"))
                        {
                            setup.Parameters.AddWithValue("m", 1000 + idx);
                            await setup.ExecuteNonQueryAsync(ct);
                        }

                        var snap = await lease.InspectSchemaAsync(ct: ct);
                        Assert.True(snap.HasMigrationsHistoryTable);
                        Assert.Equal([$"20261130_Stress_{idx:D2}"], snap.AppliedMigrations);
                        Assert.Contains("owners", snap.Tables);
                        Assert.Contains("entries", snap.Tables);

                        await using var read = ds.CreateCommand("SELECT marker FROM entries WHERE id = 1");
                        return Convert.ToInt32(await read.ExecuteScalarAsync(ct));
                    }, Token)));

                Assert.Equal(Enumerable.Range(1000, 16), results);
                Assert.Equal(0, pool.ActiveLeaseCount);
                Assert.Equal(16, pool.TotalLeasesCreated);
            }
            finally
            {
                await monitorCts.CancelAsync();
                try { await monitorTask; }
                catch (OperationCanceledException) { }
            }

            // A backend may remain visible just after its slot has been released.
            Assert.True(
                maxObservedAdminBackends <= 3,
                $"Observed {maxObservedAdminBackends} concurrent management sessions with a limit of 2.");
        }

        Assert.Equal(0, await CountSchemasWithPrefixAsync(cs, uniquePrefix));
    }

    [Fact]
    public async Task ConcurrentPoolDisposeDrainsInFlightAndHandlesStuckInitializerTimeout()
    {
        var cs = await RequireTestConnectionStringAsync();
        var racePrefix = $"krac_{Guid.NewGuid().ToString("N")[..8]}";
        {
            await using var racePool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
            {
                SchemaPrefix = racePrefix,
                MaxConcurrentLeases = 8,
                MaxConcurrentAdminOperations = 2,
            });
            _ = await racePool.LeaseAsync(ct: Token);
            _ = await racePool.LeaseAsync(ct: Token);

            var enteredInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? racingSchema = null;

            var leaseTask = racePool.LeaseWithAsync(async (lease, ct) =>
            {
                racingSchema = lease.SchemaName;
                enteredInit.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }, Token).AsTask();

            await enteredInit.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            // Concurrent callers must await the same cleanup.
            await Task.WhenAll(racePool.DisposeAsync().AsTask(), racePool.DisposeAsync().AsTask());

            var disposedEx = await Assert.ThrowsAsync<ObjectDisposedException>(async () => await leaseTask);
            Assert.Contains("closed", disposedEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(racingSchema);
            Assert.Equal(0, racePool.ActiveLeaseCount);
            Assert.Equal(0, await CountSchemasWithPrefixAsync(cs, racePrefix));
        }

        // An initializer that ignores cancellation must still time out during pool disposal.
        var stuckPrefix = $"kstc_{Guid.NewGuid().ToString("N")[..8]}";
        var releaseStuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<KombajnSchemaLease>? stuckTask = null;
        try
        {
            var stuckPool = KombajnSchemaPool.FromConnectionString(cs, new KombajnSchemaPoolOptions
            {
                SchemaPrefix = stuckPrefix,
                CleanupTimeout = TimeSpan.FromSeconds(1),
            });
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stuckTask = stuckPool.LeaseWithAsync(async (_, _) =>
            {
                entered.TrySetResult();
                await releaseStuck.Task;
            }, Token).AsTask();

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var agg = await Assert.ThrowsAsync<AggregateException>(async () => await stuckPool.DisposeAsync());
            Assert.Contains(agg.Flatten().InnerExceptions, e => e is TimeoutException);

            // Let the late initializer finish and verify cleanup.
            releaseStuck.TrySetResult();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await stuckTask);
            Assert.Equal(0, await CountSchemasWithPrefixAsync(cs, stuckPrefix));
        }
        finally
        {
            releaseStuck.TrySetResult();
            if (stuckTask is not null)
            {
                try { await stuckTask; }
                catch { }
            }
        }
    }

    private static async Task<int> CountSchemasWithPrefixAsync(string cs, string prefix)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(Token);
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM pg_catalog.pg_namespace WHERE nspname LIKE @pattern ESCAPE '\\'",
            conn);
        cmd.Parameters.AddWithValue("pattern", prefix.Replace("_", "\\_", StringComparison.Ordinal) + "\\_%");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(Token));
    }

    private static async Task WriteAndVerifyAsync(KombajnSchemaLease lease, int value)
    {
        await using var conn = await lease.OpenConnectionAsync(Token);
        await using var cmd = new NpgsqlCommand(
            "CREATE TABLE items (val int NOT NULL); INSERT INTO items VALUES (@v);",
            conn);
        cmd.Parameters.AddWithValue("v", value);
        await cmd.ExecuteNonQueryAsync(Token);
    }

    private static async Task<int> ScalarIntAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(Token));
    }

    private static async Task<bool> SchemaExistsAsync(string cs, string schemaName)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(Token);
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = @s)",
            conn);
        cmd.Parameters.AddWithValue("s", schemaName);
        return (bool)(await cmd.ExecuteScalarAsync(Token))!;
    }
}
