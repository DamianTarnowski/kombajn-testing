using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Kombajn.Postgres;

/// <summary>
/// Settings for a pool of disposable PostgreSQL schemas. Use a dedicated test database and a role restricted to
/// it.
/// </summary>
public sealed record KombajnSchemaPoolOptions
{
    /// <summary>
    /// Lowercase ASCII letters, digits and underscores. Use 2 to 21 characters, start with a letter and avoid
    /// the pg_ prefix.
    /// </summary>
    public string SchemaPrefix { get; init; } = "kombajn_s";

    /// <summary>
    /// Append the public schema for extensions installed there. Disabled by default. Only enable this for a
    /// trusted test database.
    /// </summary>
    public bool IncludePublicInSearchPath { get; init; }

    /// <summary>Require local loopback hosts or a local Unix socket. Enabled by default.</summary>
    public bool RequireLoopbackHost { get; init; } = true;

    /// <summary>
    /// Allow a nonstandard test database name. The names postgres, template0 and template1 are always rejected.
    /// </summary>
    public bool AllowNonStandardDatabaseName { get; init; }

    /// <summary>Timeout for a schema cleanup operation, from one to 300 seconds.</summary>
    public TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum simultaneous active and initializing leases. Requests beyond this limit fail immediately.
    /// </summary>
    public int MaxConcurrentLeases { get; init; } = 4;

    /// <summary>Limits the number of leases issued over the lifetime of the pool.</summary>
    public int MaxLeases { get; init; } = 4096;

    /// <summary>
    /// Upper bound on Npgsql MaxPoolSize per data source or connection pool. Each source can have a separate
    /// pool of connections.
    /// </summary>
    public int MaxPoolSizePerLease { get; init; } = 4;

    /// <summary>Maximum number of tracked data sources per lease.</summary>
    public int MaxDataSourcesPerLease { get; init; } = 1;

    /// <summary>
    /// Bounds concurrent management operations, including schema creation, inspection and teardown.
    /// </summary>
    public int MaxConcurrentAdminOperations { get; init; } = 2;
}

/// <summary>
/// Provides independent schemas inside a single existing PostgreSQL test database. Use one pool per test suite
/// and a fresh lease per test.
/// </summary>
public sealed class KombajnSchemaPool : IAsyncDisposable
{
    /// <summary>
    /// Default environment variable for an explicit connection to a disposable test database.
    /// </summary>
    public const string DefaultConnectionEnvVar = "KOMBAJN_TEST_PG";

    private const int MaxInspectionItems = 16384;

    private enum OwnSchemaOperation
    {
        Drop,
        Inspect,
    }

    private static readonly AsyncLocal<KombajnSchemaPool?> CurrentInitializerPool = new();
    private static readonly Regex PrefixPattern = new(@"^[a-z][a-z0-9_]{1,20}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ForbiddenDatabases = new(StringComparer.OrdinalIgnoreCase)
    {
        "postgres",
        "template0",
        "template1",
    };

    private readonly string adminConnectionString;
    private readonly string baseAppConnectionString;
    private readonly KombajnSchemaPoolOptions options;
    private readonly string poolId;
    private readonly object sync = new();
    private readonly HashSet<KombajnSchemaLease> activeLeases = [];
    private readonly HashSet<string> failedCleanupSchemas = new(StringComparer.Ordinal);
    // A late initializer can still observe its cancellation token after a drain timeout. Keep the token
    // source alive in that case.
    private readonly CancellationTokenSource disposeCts = new();
    private readonly TaskCompletionSource disposeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource inFlightDrainedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim adminGate;
    private int inFlightCreates;
    private int totalLeasesCreated;
    private bool disposed;

    private KombajnSchemaPool(
        string adminConnectionString,
        string baseAppConnectionString,
        string database,
        KombajnSchemaPoolOptions options)
    {
        this.adminConnectionString = adminConnectionString;
        this.baseAppConnectionString = baseAppConnectionString;
        Database = database;
        this.options = options;
        poolId = Guid.NewGuid().ToString("N")[..12];
        adminGate = new SemaphoreSlim(options.MaxConcurrentAdminOperations, options.MaxConcurrentAdminOperations);
    }

    /// <summary>Name of the target test database.</summary>
    public string Database { get; }

    /// <summary>Prefix for names allocated by this pool.</summary>
    public string SchemaPrefix => options.SchemaPrefix;

    internal TimeSpan CleanupTimeout => options.CleanupTimeout;

    internal int MaxDataSourcesPerLease => options.MaxDataSourcesPerLease;

    /// <summary>Number of registered leases, excluding those still initializing.</summary>
    public int ActiveLeaseCount
    {
        get
        {
            lock (sync)
                return activeLeases.Count;
        }
    }

    /// <summary>
    /// Names for which cleanup reported an error, including failures during initialization.
    /// This historical snapshot can include schemas already removed by a later manual cleanup.
    /// </summary>
    public IReadOnlyList<string> FailedCleanupSchemas
    {
        get
        {
            lock (sync)
                return Array.AsReadOnly(failedCleanupSchemas.Order(StringComparer.Ordinal).ToArray());
        }
    }

    /// <summary>Total number of leases successfully issued by this pool.</summary>
    public int TotalLeasesCreated
    {
        get
        {
            lock (sync)
                return totalLeasesCreated;
        }
    }

    /// <summary>True once pool disposal starts.</summary>
    public bool IsDisposed
    {
        get
        {
            lock (sync)
                return disposed;
        }
    }

    /// <summary>
    /// Checks the supplied connection settings and creates a pool. Connections are opened on demand. Standard
    /// database names start with kombajn_ or test_ or end in _test, _tests or _sandbox.
    /// </summary>
    public static KombajnSchemaPool FromConnectionString(string connectionString, KombajnSchemaPoolOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Supply a PostgreSQL connection string.", nameof(connectionString));

        var effective = options ?? new KombajnSchemaPoolOptions();
        ValidateOptions(effective);

        NpgsqlConnectionStringBuilder parsed;
        try
        {
            parsed = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Do not include the parser error or any part of the connection string in this exception.
            throw new ArgumentException("Invalid PostgreSQL connection string.", nameof(connectionString));
        }

        if (!string.IsNullOrWhiteSpace(parsed.Options))
            throw new InvalidOperationException(
                "The connection string cannot include Options because it could change the search path.");

        // Npgsql 11 removed the property. Avoid emitting a reference to its setter in either target.
        if (parsed.TryGetValue("Multiplexing", out var multiplexing) && multiplexing is true)
            throw new InvalidOperationException("Schema leases require regular Npgsql connections.");

        var database = (parsed.Database ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(database))
            throw new ArgumentException("Specify the Database setting explicitly.", nameof(connectionString));
        if (ForbiddenDatabases.Contains(database))
            throw new InvalidOperationException("System databases cannot host test schemas.");
        if (!effective.AllowNonStandardDatabaseName && !IsStandardTestDatabaseName(database))
            throw new InvalidOperationException(
                "Use a test database name starting with kombajn_ or test_ or ending in _test, _tests or _sandbox. "
                + "Use AllowNonStandardDatabaseName only for an isolated test database.");

        var host = (parsed.Host ?? string.Empty).Trim();
        if (effective.RequireLoopbackHost && !IsLoopbackHost(host))
            throw new InvalidOperationException(
                "Expected a local PostgreSQL host. "
                + "Use localhost, a loopback address or a local Unix socket.");

        var effectiveMaxPool = parsed.MaxPoolSize > 0
            ? Math.Min(parsed.MaxPoolSize, effective.MaxPoolSizePerLease)
            : effective.MaxPoolSizePerLease;

        var appBuilder = new NpgsqlConnectionStringBuilder(parsed.ConnectionString)
        {
            Database = database,
            Host = host,
            MaxPoolSize = effectiveMaxPool,
            PersistSecurityInfo = false,
            IncludeErrorDetail = false,
            LogParameters = false,
            IncludeFailedBatchedCommand = false,
        };
        var adminBuilder = new NpgsqlConnectionStringBuilder(appBuilder.ConnectionString)
        {
            Pooling = false,
            Enlist = false,
            SearchPath = "pg_catalog",
            ApplicationName = "kombajn_schema_pool_admin",
        };
        return new KombajnSchemaPool(adminBuilder.ConnectionString, appBuilder.ConnectionString, database, effective);
    }

    /// <summary>
    /// Reads a test connection string from one environment variable. Missing or empty values cause an
    /// exception.
    /// </summary>
    public static KombajnSchemaPool FromEnvironment(
        string environmentVariable = DefaultConnectionEnvVar,
        KombajnSchemaPoolOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(environmentVariable))
            throw new ArgumentException("Supply the name of the environment variable.", nameof(environmentVariable));

        var raw = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                $"Set '{environmentVariable}' to a PostgreSQL connection string for a disposable test database.");

        return FromConnectionString(raw, options);
    }

    /// <summary>
    /// Creates a fresh schema and optionally initializes it using a scoped connection. A failed initialization
    /// triggers cleanup before the exception propagates. Dispose the returned lease after all operations
    /// finish.
    /// </summary>
    public ValueTask<KombajnSchemaLease> LeaseAsync(
        Func<NpgsqlConnection, string, CancellationToken, Task>? initializeAsync = null,
        CancellationToken ct = default)
    {
        if (initializeAsync is null)
            return LeaseCoreAsync(null, ct);

        return LeaseCoreAsync(
            async (lease, token) =>
            {
                await using var initConn = await lease.OpenConnectionAsync(token).ConfigureAwait(false);
                await initializeAsync(initConn, lease.SchemaName, token).ConfigureAwait(false);
            },
            ct);
    }

    /// <summary>
    /// Initializes a fresh schema through its lease. The initialization token observes both caller cancellation
    /// and pool disposal.
    /// </summary>
    public ValueTask<KombajnSchemaLease> LeaseWithAsync(
        Func<KombajnSchemaLease, CancellationToken, Task> initializeAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(initializeAsync);
        return LeaseCoreAsync(initializeAsync, ct);
    }

    /// <summary>
    /// Runs a callback with a new lease and disposes it on completion, including failure or cancellation. If
    /// both callback and disposal fail, the aggregate contains both errors.
    /// </summary>
    public Task RunInSchemaAsync(
        Func<KombajnSchemaLease, CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RunInSchemaAsync<bool>(
            async (lease, token) =>
            {
                await action(lease, token).ConfigureAwait(false);
                return true;
            },
            ct);
    }

    /// <summary>
    /// Returns the result after the callback and cleanup complete. Do not return an object that requires the
    /// lease to remain open.
    /// </summary>
    public async Task<TResult> RunInSchemaAsync<TResult>(
        Func<KombajnSchemaLease, CancellationToken, Task<TResult>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var lease = await LeaseCoreAsync(null, ct).ConfigureAwait(false);
        Exception? actionError = null;
        try
        {
            return await action(lease, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            actionError = ex;
            throw;
        }
        finally
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupError) when (actionError is not null)
            {
                throw new AggregateException(
                    $"The action and cleanup both failed for schema '{lease.SchemaName}'.",
                    actionError,
                    cleanupError);
            }
        }
    }

    private async ValueTask<KombajnSchemaLease> LeaseCoreAsync(
        Func<KombajnSchemaLease, CancellationToken, Task>? initializeLeaseAsync,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CancellationToken poolDisposeToken;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (activeLeases.Count + inFlightCreates >= options.MaxConcurrentLeases)
                throw new InvalidOperationException(
                    $"The limit of {options.MaxConcurrentLeases} concurrent schema leases was reached.");
            if (totalLeasesCreated + inFlightCreates >= options.MaxLeases)
                throw new InvalidOperationException(
                    $"The lifetime limit of {options.MaxLeases} leases per schema pool was reached.");
            inFlightCreates++;
            poolDisposeToken = disposeCts.Token;
        }

        var inFlightSlotHeld = true;
        try
        {
            var leaseId = Guid.NewGuid().ToString("N")[..16];
            var schemaName = $"{options.SchemaPrefix}_{leaseId}";
            var searchPath = options.IncludePublicInSearchPath ? $"{schemaName},public" : schemaName;
            var appName = $"{options.SchemaPrefix}_{leaseId}";
            var marker = $"kombajn-schema-lease:pool={poolId};id={leaseId}";
            var lockKey = long.Parse(leaseId.AsSpan(0, 15), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

            var leaseCs = new NpgsqlConnectionStringBuilder(baseAppConnectionString)
            {
                SearchPath = searchPath,
                ApplicationName = appName,
            }.ConnectionString;

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, poolDisposeToken);
            var createCt = linkedCts.Token;

            // Cleanup is only needed after attempting the schema creation.
            var schemaCreateAttempted = false;
            try
            {
                await ExecuteAdminAsync(async (admin, token) =>
                {
                    await using var tx = await admin.BeginTransactionAsync(token).ConfigureAwait(false);
                    await AcquireLockAsync(admin, tx, lockKey, token).ConfigureAwait(false);
                    await using var cmd = admin.CreateCommand();
                    cmd.Transaction = tx;
                    // The schema name and marker use a checked prefix and internally generated identifiers.
                    cmd.CommandText = $"CREATE SCHEMA \"{schemaName}\"; COMMENT ON SCHEMA \"{schemaName}\" IS '{marker}';";
                    schemaCreateAttempted = true;
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    await tx.CommitAsync(token).ConfigureAwait(false);
                    return true;
                }, createCt).ConfigureAwait(false);
            }
            catch (Exception createError)
            {
                if (schemaCreateAttempted)
                    await CleanupOrphanBestEffortAsync(schemaName, marker, lockKey, createError).ConfigureAwait(false);
                if (poolDisposeToken.IsCancellationRequested && !ct.IsCancellationRequested)
                    throw new ObjectDisposedException(
                        $"The {nameof(KombajnSchemaPool)} pool closed while creating schema '{schemaName}'.",
                        createError);
                throw;
            }

            var lease = new KombajnSchemaLease(this, schemaName, searchPath, leaseCs, marker, lockKey);

            // Initialize before registration to keep disposal from racing a partially configured lease.
            if (initializeLeaseAsync is not null)
            {
                var previousPool = CurrentInitializerPool.Value;
                CurrentInitializerPool.Value = this;
                try
                {
                    await initializeLeaseAsync(lease, createCt).ConfigureAwait(false);
                    createCt.ThrowIfCancellationRequested();
                    if (lease.IsDisposed)
                        throw new ObjectDisposedException(
                            nameof(KombajnSchemaLease),
                            $"The initializer closed the lease for schema '{schemaName}' prematurely.");
                }
                catch (Exception initError)
                {
                    await DisposeFailedLeaseAsync(lease, initError).ConfigureAwait(false);
                    if (poolDisposeToken.IsCancellationRequested && !ct.IsCancellationRequested)
                        throw new ObjectDisposedException(
                            $"The {nameof(KombajnSchemaPool)} pool closed while initializing schema '{schemaName}'.",
                            initError);
                    throw;
                }
                finally
                {
                    CurrentInitializerPool.Value = previousPool;
                }
            }

            var disposedDuringCreate = false;
            lock (sync)
            {
                if (disposed)
                {
                    disposedDuringCreate = true;
                }
                else
                {
                    inFlightCreates--;
                    inFlightSlotHeld = false;
                    activeLeases.Add(lease);
                    totalLeasesCreated++;
                }
            }

            if (disposedDuringCreate)
            {
                var disposedError = new ObjectDisposedException(
                    nameof(KombajnSchemaPool),
                    $"The pool closed while creating the lease for schema '{schemaName}'.");
                await DisposeFailedLeaseAsync(lease, disposedError).ConfigureAwait(false);
                throw disposedError;
            }

            return lease;
        }
        finally
        {
            if (inFlightSlotHeld)
            {
                var signalDrained = false;
                lock (sync)
                {
                    inFlightCreates--;
                    signalDrained = disposed && inFlightCreates == 0;
                }
                if (signalDrained)
                    inFlightDrainedTcs.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Stops accepting leases, cancels pending initialization and disposes registered leases. Wait for tests
    /// and application connections to finish before disposing the pool.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (ReferenceEquals(CurrentInitializerPool.Value, this))
        {
            throw new InvalidOperationException(
                "Cannot dispose a pool from within its own lease initializer.");
        }

        KombajnSchemaLease[]? remaining = null;
        var shouldRun = false;
        lock (sync)
        {
            if (!disposed)
            {
                disposed = true;
                shouldRun = true;
                remaining = [.. activeLeases];
                if (inFlightCreates == 0)
                    inFlightDrainedTcs.TrySetResult();
            }
        }

        if (shouldRun)
            _ = RunDisposeAsync(remaining!);

        return new ValueTask(disposeTcs.Task);
    }

    private async Task RunDisposeAsync(KombajnSchemaLease[] remaining)
    {
        try
        {
            List<Exception>? errors = null;
            try { await disposeCts.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }

            if (remaining.Length > 0)
            {
                var leaseErrors = await Task.WhenAll(remaining.Select(async lease =>
                {
                    try
                    {
                        await lease.DisposeAsync().ConfigureAwait(false);
                        return (Exception?)null;
                    }
                    catch (Exception error)
                    {
                        return error;
                    }
                })).ConfigureAwait(false);

                foreach (var error in leaseErrors)
                {
                    if (error is not null)
                    {
                        errors ??= [];
                        errors.Add(error);
                    }
                }
            }

            var drainBudget = TimeSpan.FromTicks(options.CleanupTimeout.Ticks * 2);
            var drained = false;
            try
            {
                await inFlightDrainedTcs.Task.WaitAsync(drainBudget).ConfigureAwait(false);
                drained = true;
            }
            catch (TimeoutException)
            {
                errors ??= [];
                errors.Add(new TimeoutException(
                    $"Timed out after {drainBudget.TotalSeconds:0.#} seconds waiting for pending lease creation."));
            }

            if (drained)
                disposeCts.Dispose();

            if (errors is { Count: > 0 })
            {
                disposeTcs.TrySetException(new AggregateException("One or more schema leases could not be cleaned up.", errors));
                return;
            }

            disposeTcs.TrySetResult();
        }
        catch (Exception error)
        {
            disposeTcs.TrySetException(error);
        }
    }

    /// <inheritdoc />
    public override string ToString() => $"{nameof(KombajnSchemaPool)} (database={Database}, prefix={SchemaPrefix})";

    internal async ValueTask<NpgsqlConnection> OpenAdminAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(adminConnectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var verifyDb = conn.CreateCommand();
            verifyDb.CommandText = "SELECT current_database()";
            var actualDb = (string?)(await verifyDb.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (!string.Equals(actualDb, Database, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The open connection uses database '{actualDb}' instead of '{Database}'.");
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<TResult> ExecuteAdminAsync<TResult>(
        Func<NpgsqlConnection, CancellationToken, Task<TResult>> operation,
        CancellationToken ct)
    {
        await adminGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var admin = await OpenAdminAsync(ct).ConfigureAwait(false);
            return await operation(admin, ct).ConfigureAwait(false);
        }
        finally
        {
            adminGate.Release();
        }
    }

    internal async Task DropOwnedSchemaAsync(string schemaName, string marker, long lockKey)
    {
        var queueBudget = TimeSpan.FromTicks(Math.Max(options.CleanupTimeout.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
        using var queueTimeoutCts = new CancellationTokenSource(queueBudget);
        try
        {
            await adminGate.WaitAsync(queueTimeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (queueTimeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {queueBudget.TotalSeconds:0.#} seconds waiting for cleanup capacity for schema '{schemaName}'.");
        }

        try
        {
            using var opTimeoutCts = new CancellationTokenSource(options.CleanupTimeout);
            var ct = opTimeoutCts.Token;
            try
            {
                await using var admin = await OpenAdminAsync(ct).ConfigureAwait(false);
                await using var tx = await admin.BeginTransactionAsync(ct).ConfigureAwait(false);
                await using (var lockTimeout = admin.CreateCommand())
                {
                    lockTimeout.Transaction = tx;
                    lockTimeout.CommandText = "SET LOCAL lock_timeout = '5s'";
                    await lockTimeout.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                await AcquireLockAsync(admin, tx, lockKey, ct).ConfigureAwait(false);

                var ownedOid = await VerifyOwnSchemaAsync(admin, tx, schemaName, marker, ct, OwnSchemaOperation.Drop).ConfigureAwait(false);
                if (ownedOid is not null)
                {
                    await SchemaTeardownPlan.ExecuteAsync(
                        admin,
                        tx,
                        schemaName,
                        ownedOid.Value,
                        async innerToken =>
                        {
                            var check = await VerifyOwnSchemaAsync(admin, tx, schemaName, marker, innerToken, OwnSchemaOperation.Drop).ConfigureAwait(false);
                            if (check != ownedOid)
                                throw new InvalidOperationException($"Schema '{schemaName}' changed identity during cleanup.");
                        },
                        ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);

                await using var verify = admin.CreateCommand();
                verify.CommandText = "SELECT NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = @schema)";
                verify.Parameters.AddWithValue("schema", schemaName);
                if (await verify.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
                    throw new InvalidOperationException($"Schema '{schemaName}' still exists after DROP SCHEMA.");
            }
            catch (OperationCanceledException) when (opTimeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out after {options.CleanupTimeout.TotalSeconds:0.#} seconds cleaning up schema '{schemaName}'.");
            }
        }
        finally
        {
            adminGate.Release();
        }
    }

    internal void Unregister(KombajnSchemaLease lease, bool failed)
    {
        lock (sync)
        {
            activeLeases.Remove(lease);
            if (failed)
                failedCleanupSchemas.Add(lease.SchemaName);
        }
    }

    internal ValueTask<KombajnSchemaInspection> InspectOwnedSchemaAsync(
        string schemaName,
        string marker,
        string migrationsHistoryTable,
        CancellationToken ct)
    {
        return ExecuteAdminAsync(async (admin, token) =>
        {
            await using var tx = await admin.BeginTransactionAsync(IsolationLevel.RepeatableRead, token).ConfigureAwait(false);

            // These settings live only for the duration of this read-only transaction.
            await using (var guardCmd = admin.CreateCommand())
            {
                guardCmd.Transaction = tx;
                guardCmd.CommandText = "SET TRANSACTION READ ONLY; SET LOCAL lock_timeout = '5s'; SET LOCAL statement_timeout = '30s';";
                await guardCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var ownedOid = await VerifyOwnSchemaAsync(admin, tx, schemaName, marker, token, OwnSchemaOperation.Inspect).ConfigureAwait(false);
            if (ownedOid is null)
                throw new InvalidOperationException($"Schema '{schemaName}' does not exist in database '{Database}'.");

            var tables = new List<string>();
            var views = new List<string>();
            var sequences = new List<string>();

            await using (var relCmd = admin.CreateCommand())
            {
                relCmd.Transaction = tx;
                relCmd.CommandText = $"""
                    SELECT c.relname, c.relkind::text
                    FROM pg_catalog.pg_class c
                    WHERE c.relnamespace = @oid
                      AND c.relkind IN ('r', 'p', 'v', 'm', 'S')
                    ORDER BY c.relname COLLATE "C"
                    LIMIT {MaxInspectionItems + 1}
                    """;
                relCmd.Parameters.AddWithValue("oid", ownedOid.Value);
                var relationCount = 0;
                await using var reader = await relCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    relationCount++;
                    if (relationCount > MaxInspectionItems)
                        throw new InvalidOperationException(
                            $"Schema '{schemaName}' exceeds the inspection limit of {MaxInspectionItems} objects.");
                    var relName = reader.GetString(0);
                    var relKind = reader.GetString(1);
                    switch (relKind)
                    {
                        case "r":
                        case "p":
                            tables.Add(relName);
                            break;
                        case "v":
                        case "m":
                            views.Add(relName);
                            break;
                        case "S":
                            sequences.Add(relName);
                            break;
                    }
                }
            }

            var hasMigrationsHistoryTable = false;
            var appliedMigrations = new List<string>();

            if (tables.Contains(migrationsHistoryTable, StringComparer.Ordinal))
            {
                await using var colCmd = admin.CreateCommand();
                colCmd.Transaction = tx;
                colCmd.CommandText = """
                    SELECT EXISTS (
                        SELECT 1
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
                        WHERE c.relnamespace = @oid
                          AND c.relname = @history
                          AND c.relkind IN ('r', 'p')
                          AND a.attname = 'MigrationId'
                          AND a.attnum > 0
                          AND NOT a.attisdropped
                    )
                    """;
                colCmd.Parameters.AddWithValue("oid", ownedOid.Value);
                colCmd.Parameters.AddWithValue("history", migrationsHistoryTable);
                hasMigrationsHistoryTable = await colCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is true;

                if (hasMigrationsHistoryTable)
                {
                    await using var histCmd = admin.CreateCommand();
                    histCmd.Transaction = tx;
                    histCmd.CommandText =
                        $"SELECT \"MigrationId\"::text FROM {QuoteIdentifier(schemaName)}.{QuoteIdentifier(migrationsHistoryTable)} "
                        + $"ORDER BY \"MigrationId\"::text COLLATE \"C\" LIMIT {MaxInspectionItems + 1}";
                    await using var reader = await histCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        if (reader.IsDBNull(0))
                            throw new InvalidOperationException(
                                $"The MigrationId column of '{schemaName}.{migrationsHistoryTable}' contains a null value.");
                        appliedMigrations.Add(reader.GetString(0));
                        if (appliedMigrations.Count > MaxInspectionItems)
                            throw new InvalidOperationException(
                                $"The migration table '{schemaName}.{migrationsHistoryTable}' exceeds {MaxInspectionItems} entries.");
                    }
                }
            }

            await tx.RollbackAsync(token).ConfigureAwait(false);

            return new KombajnSchemaInspection(
                schemaName,
                tables,
                views,
                sequences,
                hasMigrationsHistoryTable,
                appliedMigrations);
        }, ct);
    }

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private async Task CleanupOrphanBestEffortAsync(string schemaName, string marker, long lockKey, Exception originalError)
    {
        try
        {
            await DropOwnedSchemaAsync(schemaName, marker, lockKey).ConfigureAwait(false);
        }
        catch (Exception cleanupError)
        {
            lock (sync)
                failedCleanupSchemas.Add(schemaName);
            throw new AggregateException(
                $"Creation and cleanup both failed for schema '{schemaName}'.",
                originalError,
                cleanupError);
        }
    }

    private static async Task DisposeFailedLeaseAsync(KombajnSchemaLease lease, Exception originalError)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanupError)
        {
            throw new AggregateException(
                $"Initialization and cleanup both failed for schema '{lease.SchemaName}'.",
                originalError,
                cleanupError);
        }
    }

    private static async Task<long?> VerifyOwnSchemaAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schemaName,
        string expectedMarker,
        CancellationToken ct,
        OwnSchemaOperation operation = OwnSchemaOperation.Drop)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT n.oid::bigint, pg_get_userbyid(n.nspowner), coalesce(obj_description(n.oid, 'pg_namespace'), '')
            FROM pg_namespace n
            WHERE n.nspname = @schema
            """;
        cmd.Parameters.AddWithValue("schema", schemaName);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;

        var oid = reader.GetInt64(0);
        var owner = reader.GetString(1);
        var comment = reader.GetString(2);
        await reader.CloseAsync().ConfigureAwait(false);

        await using var who = connection.CreateCommand();
        who.Transaction = transaction;
        who.CommandText = "SELECT current_user";
        var currentUser = (string)(await who.ExecuteScalarAsync(ct).ConfigureAwait(false))!;

        if (!string.Equals(owner, currentUser, StringComparison.Ordinal)
            || !string.Equals(comment, expectedMarker, StringComparison.Ordinal))
        {
            var verb = operation == OwnSchemaOperation.Inspect ? "inspect" : "drop";
            throw new InvalidOperationException(
                $"Cannot {verb} schema '{schemaName}' because the owner or lease marker does not match.");
        }

        return oid;
    }

    private static async Task AcquireLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long lockKey,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT pg_advisory_xact_lock(@key)";
        cmd.Parameters.AddWithValue("key", lockKey);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void ValidateOptions(KombajnSchemaPoolOptions options)
    {
        if (string.IsNullOrEmpty(options.SchemaPrefix)
            || !PrefixPattern.IsMatch(options.SchemaPrefix)
            || options.SchemaPrefix.StartsWith("pg_", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Use 2 to 21 lowercase letters, digits or underscores for SchemaPrefix. Start with a letter and avoid pg_.",
                nameof(options));
        }
        if (options.CleanupTimeout < TimeSpan.FromSeconds(1) || options.CleanupTimeout > TimeSpan.FromSeconds(300))
            throw new ArgumentOutOfRangeException(nameof(options), "CleanupTimeout must be between 1 and 300 seconds.");
        if (options.MaxConcurrentLeases is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentLeases must be between 1 and 512.");
        if (options.MaxLeases is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxLeases must be between 1 and 16384.");
        if (options.MaxPoolSizePerLease is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPoolSizePerLease must be between 1 and 100.");
        if (options.MaxDataSourcesPerLease is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDataSourcesPerLease must be between 1 and 16.");
        if (options.MaxConcurrentAdminOperations is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentAdminOperations must be between 1 and 32.");
    }

    private static bool IsStandardTestDatabaseName(string database)
    {
        var low = database.ToLowerInvariant();
        return low.StartsWith("kombajn_", StringComparison.Ordinal)
            || low.StartsWith("test_", StringComparison.Ordinal)
            || low.EndsWith("_test", StringComparison.Ordinal)
            || low.EndsWith("_tests", StringComparison.Ordinal)
            || low.EndsWith("_sandbox", StringComparison.Ordinal);
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrEmpty(host))
            return false;
        foreach (var part in host.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrEmpty(part))
                return false;
            var isLocal = string.Equals(part, "127.0.0.1", StringComparison.Ordinal)
                || string.Equals(part, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(part, "::1", StringComparison.Ordinal)
                || string.Equals(part, "[::1]", StringComparison.Ordinal)
                || part.StartsWith("/", StringComparison.Ordinal);
            if (!isLocal)
                return false;
        }
        return true;
    }
}

/// <summary>
/// A read-only snapshot of the leased schema. Compare list contents explicitly when checking a snapshot.
/// </summary>
/// <param name="SchemaName">The inspected schema.</param>
/// <param name="Tables">Sorted table names, including partitioned tables.</param>
/// <param name="Views">Sorted view and materialized view names.</param>
/// <param name="Sequences">Sorted sequence names.</param>
/// <param name="HasMigrationsHistoryTable">Whether the requested table has a MigrationId column.</param>
/// <param name="AppliedMigrations">Sorted migration IDs in that table.</param>
public sealed record KombajnSchemaInspection(
    string SchemaName,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> Views,
    IReadOnlyList<string> Sequences,
    bool HasMigrationsHistoryTable,
    IReadOnlyList<string> AppliedMigrations);

/// <summary>
/// An isolated search path and a set of tracked data sources for one test. Await disposal before reusing the
/// database for another test suite.
/// </summary>
public sealed class KombajnSchemaLease : IAsyncDisposable
{
    /// <summary>Default name of the Entity Framework Core migrations history table.</summary>
    public const string DefaultMigrationsHistoryTable = "__EFMigrationsHistory";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly KombajnSchemaPool pool;
    private readonly string connectionString;
    private readonly string marker;
    private readonly long lockKey;
    private readonly object sync = new();
    private readonly List<NpgsqlDataSource> dataSources = [];
    private readonly CancellationTokenSource leaseDisposeCts = new();
    private readonly TaskCompletionSource inspectionsDrainedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource disposeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int inFlightInspections;
    private int disposeStarted;

    internal KombajnSchemaLease(
        KombajnSchemaPool pool,
        string schemaName,
        string searchPath,
        string connectionString,
        string marker,
        long lockKey)
    {
        this.pool = pool;
        SchemaName = schemaName;
        SearchPath = searchPath;
        this.connectionString = connectionString;
        this.marker = marker;
        this.lockKey = lockKey;
    }

    /// <summary>The generated schema name for this lease.</summary>
    public string SchemaName { get; }

    /// <summary>
    /// The schema to supply to the Entity Framework Core migrations history table configuration.
    /// </summary>
    public string MigrationsHistorySchema => SchemaName;

    /// <summary>The search path used for new application connections.</summary>
    public string SearchPath { get; }

    /// <summary>
    /// Returns the connection string for configuring an application or ORM. The string can contain credentials.
    /// Never write it to logs or test reports.
    /// </summary>
    public string GetConnectionString()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
        return connectionString;
    }

    /// <summary>True once lease disposal starts.</summary>
    public bool IsDisposed => Volatile.Read(ref disposeStarted) != 0;

    /// <summary>
    /// Creates a data source scoped to this lease. The lease disposes tracked data sources before dropping the
    /// schema.
    /// </summary>
    public NpgsqlDataSource CreateDataSource()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
            if (dataSources.Count >= pool.MaxDataSourcesPerLease)
                throw new InvalidOperationException(
                    $"The limit of {pool.MaxDataSourcesPerLease} data sources per schema lease was reached.");
            var ds = NpgsqlDataSource.Create(connectionString);
            dataSources.Add(ds);
            return ds;
        }
    }

    /// <summary>
    /// Configures and registers a scoped data source. Use trusted configuration callbacks. The pool checks
    /// connection settings and limits, but callbacks can install behavior of their own.
    /// </summary>
    public NpgsqlDataSource CreateDataSource(Action<NpgsqlDataSourceBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
            if (dataSources.Count >= pool.MaxDataSourcesPerLease)
                throw new InvalidOperationException(
                    $"The limit of {pool.MaxDataSourcesPerLease} data sources per schema lease was reached.");
        }

        var baseline = new NpgsqlConnectionStringBuilder(connectionString);
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        configure(builder);
        ValidateConfiguredDataSourceBuilder(builder.ConnectionStringBuilder, baseline);

        var ds = builder.Build();
        try
        {
            // Check the settings again after construction before registering the new data source.
            ValidateConfiguredDataSourceBuilder(builder.ConnectionStringBuilder, baseline);
        }
        catch
        {
            ds.Dispose();
            throw;
        }

        var disposedAfterBuild = false;
        var limitReached = false;
        lock (sync)
        {
            if (Volatile.Read(ref disposeStarted) != 0)
                disposedAfterBuild = true;
            else if (dataSources.Count >= pool.MaxDataSourcesPerLease)
                limitReached = true;
            else
                dataSources.Add(ds);
        }

        if (disposedAfterBuild)
        {
            ds.Dispose();
            throw new ObjectDisposedException(nameof(KombajnSchemaLease));
        }

        if (limitReached)
        {
            ds.Dispose();
            throw new InvalidOperationException(
                $"The limit of {pool.MaxDataSourcesPerLease} data sources per schema lease was reached.");
        }

        return ds;
    }

    /// <summary>
    /// Inspects tables, views, sequences and migration history inside a read-only repeatable-read transaction.
    /// Disposal of the lease cancels an active inspection.
    /// </summary>
    public async ValueTask<KombajnSchemaInspection> InspectSchemaAsync(
        string migrationsHistoryTable = DefaultMigrationsHistoryTable,
        CancellationToken ct = default)
    {
        ValidateHistoryTableName(migrationsHistoryTable);
        ct.ThrowIfCancellationRequested();

        CancellationToken leaseDisposeToken;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
            inFlightInspections++;
            leaseDisposeToken = leaseDisposeCts.Token;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, leaseDisposeToken);
            linkedCts.CancelAfter(pool.CleanupTimeout);
            try
            {
                var inspection = await pool.InspectOwnedSchemaAsync(SchemaName, marker, migrationsHistoryTable, linkedCts.Token)
                    .ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
                return inspection;
            }
            catch (Exception ex) when (Volatile.Read(ref disposeStarted) != 0)
            {
                throw new ObjectDisposedException($"The lease for schema '{SchemaName}' closed during inspection.", ex);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !leaseDisposeToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out after {pool.CleanupTimeout.TotalSeconds:0.#} seconds inspecting schema '{SchemaName}'.");
            }
        }
        finally
        {
            var signalDrained = false;
            lock (sync)
            {
                inFlightInspections--;
                signalDrained = Volatile.Read(ref disposeStarted) != 0 && inFlightInspections == 0;
            }
            if (signalDrained)
                inspectionsDrainedTcs.TrySetResult();
        }
    }

    private static void ValidateConfiguredDataSourceBuilder(
        NpgsqlConnectionStringBuilder actual,
        NpgsqlConnectionStringBuilder baseline)
    {
        if (actual.PersistSecurityInfo
            || actual.IncludeErrorDetail
            || actual.LogParameters
            || actual.IncludeFailedBatchedCommand
            || !string.IsNullOrEmpty(actual.Options))
        {
            throw new InvalidOperationException(
                "Data source configuration cannot set Options or enable credential or parameter logging.");
        }

        if (actual.MaxPoolSize < 1 || actual.MaxPoolSize > baseline.MaxPoolSize || actual.MinPoolSize > actual.MaxPoolSize)
        {
            throw new InvalidOperationException(
                $"MaxPoolSize must be between 1 and {baseline.MaxPoolSize} and at least MinPoolSize.");
        }

        if (actual.CommandTimeout < 0
            || actual.Timeout < 0
            || actual.KeepAlive < 0
            || actual.MaxAutoPrepare < 0
            || actual.AutoPrepareMinUsages < 1
            || actual.ReadBufferSize <= 0
            || actual.WriteBufferSize <= 0
            || actual.ConnectionIdleLifetime < 0
            || actual.ConnectionPruningInterval < 0)
        {
            throw new InvalidOperationException("Invalid negative or zero tuning value in the data source configuration.");
        }

        // Normalize supported tuning options before comparing all remaining settings with the scoped
        // baseline.
        var probe = new NpgsqlConnectionStringBuilder(actual.ConnectionString)
        {
            CommandTimeout = baseline.CommandTimeout,
            Timeout = baseline.Timeout,
            KeepAlive = baseline.KeepAlive,
            MaxPoolSize = baseline.MaxPoolSize,
            MaxAutoPrepare = baseline.MaxAutoPrepare,
            AutoPrepareMinUsages = baseline.AutoPrepareMinUsages,
            ReadBufferSize = baseline.ReadBufferSize,
            WriteBufferSize = baseline.WriteBufferSize,
            SocketReceiveBufferSize = baseline.SocketReceiveBufferSize,
            SocketSendBufferSize = baseline.SocketSendBufferSize,
            ConnectionIdleLifetime = baseline.ConnectionIdleLifetime,
            ConnectionPruningInterval = baseline.ConnectionPruningInterval,
        };

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in probe.Keys)
            keys.Add(key);
        foreach (string key in baseline.Keys)
            keys.Add(key);

        foreach (var key in keys)
        {
            var probeValue = probe[key];
            var baselineValue = baseline[key];
            var equal = probeValue is string ps && baselineValue is string bs
                ? string.Equals(ps, bs, StringComparison.Ordinal)
                : Equals(probeValue, baselineValue);
            if (!equal)
            {
                throw new InvalidOperationException(
                    $"The data source configuration cannot change the protected setting '{key}'.");
            }
        }
    }

    private static void ValidateHistoryTableName(string migrationsHistoryTable)
    {
        if (string.IsNullOrWhiteSpace(migrationsHistoryTable)
            || !string.Equals(migrationsHistoryTable, migrationsHistoryTable.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Use a nonempty migrations table name without leading or trailing whitespace or control characters.",
                nameof(migrationsHistoryTable));
        }

        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(migrationsHistoryTable);
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException(
                "The migrations table name contains an unpaired UTF-16 surrogate.",
                nameof(migrationsHistoryTable));
        }

        if (byteCount > 63 || migrationsHistoryTable.EnumerateRunes().Any(Rune.IsControl))
        {
            throw new ArgumentException(
                "The migrations table name must use 1 to 63 UTF-8 bytes and contain no control characters.",
                nameof(migrationsHistoryTable));
        }
    }

    /// <summary>
    /// Opens an Npgsql connection using this search path. The caller must dispose the connection before
    /// disposing the lease.
    /// </summary>
    public async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cs = GetConnectionString();
        var conn = new NpgsqlConnection(cs);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Drains inspections, disposes owned data sources and verifies schema ownership before transactional
    /// cleanup. A cleanup failure is reported to the caller.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref disposeStarted, 1, 0) == 0)
            _ = RunDisposeAsync();
        return new ValueTask(disposeTcs.Task);
    }

    /// <inheritdoc />
    public override string ToString() => $"{nameof(KombajnSchemaLease)} (schema={SchemaName})";

    private async Task RunDisposeAsync()
    {
        // A failure in an early step must not prevent the remaining cleanup work.
        List<Exception>? failures = null;
        try
        {
            try { await leaseDisposeCts.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { (failures ??= []).Add(error); }

            NpgsqlDataSource[] owned;
            lock (sync)
            {
                owned = [.. dataSources];
                dataSources.Clear();
                if (inFlightInspections == 0)
                    inspectionsDrainedTcs.TrySetResult();
            }

            var inspectionsDrained = false;
            try
            {
                await inspectionsDrainedTcs.Task.WaitAsync(pool.CleanupTimeout).ConfigureAwait(false);
                inspectionsDrained = true;
            }
            catch (TimeoutException error)
            {
                // A late inspection may still hold the cancellation token.
                (failures ??= []).Add(error);
            }

            if (inspectionsDrained)
                leaseDisposeCts.Dispose();

            foreach (var ds in owned)
            {
                try { await ds.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }

            try
            {
                if (new NpgsqlConnectionStringBuilder(connectionString).Pooling)
                {
                    using var poolKey = new NpgsqlConnection(connectionString);
                    NpgsqlConnection.ClearPool(poolKey);
                }
            }
            catch (Exception error) { (failures ??= []).Add(error); }

            await pool.DropOwnedSchemaAsync(SchemaName, marker, lockKey).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            (failures ??= []).Add(error);
        }

        pool.Unregister(this, failed: failures is not null);
        if (failures is null)
            disposeTcs.TrySetResult();
        else
            disposeTcs.TrySetException(failures.Count == 1
                ? failures[0]
                : new AggregateException($"Cleanup failed for schema '{SchemaName}'.", failures));
    }
}
