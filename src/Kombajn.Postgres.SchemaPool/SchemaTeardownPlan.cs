using System.Text;
using Npgsql;

namespace Kombajn.Postgres;

/// <summary>
/// Bounded DDL for one owned schema. Any unsupported dependency leaves the transaction uncommitted.
/// </summary>
internal static class SchemaTeardownPlan
{
    private const int MaxObjects = 4096;
    private const int MaxPasses = 32;
    private const int MaxDropAttempts = 8192;
    private const int MaxCommandBytes = 1 << 20;
    private const int MaxForeignKeyEdges = 16384;
    private const string Savepoint = "kombajn_owned_teardown";

    private enum Kind { View, Table, Sequence, Function, Procedure, Domain, Type }
    private sealed record Target(Kind Kind, long Oid, string Name, string Arguments = "");

    public static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string schema, long namespaceOid, Func<CancellationToken, Task> verifyBoundary, CancellationToken ct)
    {
        var attempts = 0;
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            ct.ThrowIfCancellationRequested();
            await verifyBoundary(ct).ConfigureAwait(false);
            var initial = await InventoryAsync(connection, transaction, namespaceOid, ct).ConfigureAwait(false);
            if (initial.Count == 0)
            {
                await ExecuteCommandAsync(connection, transaction, "DROP SCHEMA " + Quote(schema) + " RESTRICT", ct).ConfigureAwait(false);
                return;
            }
            var progress = 0;
            foreach (var kind in Enum.GetValues<Kind>())
            {
                await verifyBoundary(ct).ConfigureAwait(false);
                // Dropping a table may drop its owned sequences and row type. Refresh the inventory after
                // each batch.
                var targets = (await InventoryAsync(connection, transaction, namespaceOid, ct).ConfigureAwait(false))
                    .Where(target => target.Kind == kind).ToArray();
                if (targets.Length == 0) continue;
                if (await DropAsync(targets).ConfigureAwait(false))
                {
                    progress += targets.Length;
                    continue;
                }
                if (kind == Kind.Table)
                {
                    // Batch deletion handles foreign key cycles. In a mixed dependency graph, try smaller
                    // groups in dependency order.
                    foreach (var component in await ForeignKeyComponentsAsync(connection, transaction, namespaceOid, targets, ct).ConfigureAwait(false))
                    {
                        if (component.Length == targets.Length) continue; // The full batch already failed.
                        var ids = component.Select(target => target.Oid).ToHashSet();
                        var current = (await InventoryAsync(connection, transaction, namespaceOid, ct).ConfigureAwait(false))
                            .Where(target => target.Kind == Kind.Table && ids.Contains(target.Oid)).ToArray();
                        if (current.Length != 0 && await DropAsync(current).ConfigureAwait(false)) progress += current.Length;
                    }
                    continue;
                }
                if (targets.Length == 1) continue;
                foreach (var target in targets)
                {
                    var current = (await InventoryAsync(connection, transaction, namespaceOid, ct).ConfigureAwait(false))
                        .SingleOrDefault(candidate => candidate.Kind == kind && candidate.Oid == target.Oid);
                    if (current is not null && await DropAsync([current]).ConfigureAwait(false)) progress++;
                }
            }
            if (progress == 0) throw new InvalidOperationException("Cleanup cannot make progress without removing a dependent object.");
        }
        throw new InvalidOperationException("Schema cleanup reached the pass limit.");

        async Task<bool> DropAsync(IReadOnlyList<Target> targets)
        {
            if (++attempts > MaxDropAttempts) throw new InvalidOperationException("Schema cleanup reached the statement limit.");
            var keyword = targets[0].Kind switch
            {
                Kind.View => "VIEW", Kind.Table => "TABLE",
                Kind.Sequence => "SEQUENCE", Kind.Function => "FUNCTION", Kind.Procedure => "PROCEDURE",
                Kind.Domain => "DOMAIN", Kind.Type => "TYPE", _ => throw new InvalidOperationException("Unknown object category in schema cleanup."),
            };
            var names = targets.Select(target => Quote(schema) + "." + Quote(target.Name)
                + (target.Kind is Kind.Function or Kind.Procedure ? "(" + target.Arguments + ")" : ""));
            var sql = "DROP " + keyword + " " + string.Join(",", names) + " RESTRICT";
            if (Encoding.UTF8.GetByteCount(sql) > MaxCommandBytes) throw new InvalidOperationException("The cleanup statement exceeds the size limit.");
            await transaction.SaveAsync(Savepoint, ct).ConfigureAwait(false);
            try
            {
                if (targets[0].Kind == Kind.Table)
                {
                    // Lock owned tables only. Inherited tables may belong to another schema.
                    var locks = "LOCK TABLE " + string.Join(",", targets.Select(target => "ONLY " + Quote(schema) + "." + Quote(target.Name)))
                        + " IN ACCESS EXCLUSIVE MODE";
                    if (Encoding.UTF8.GetByteCount(locks) > MaxCommandBytes) throw new InvalidOperationException("The table lock statement exceeds the size limit.");
                    await ExecuteCommandAsync(connection, transaction, locks, ct).ConfigureAwait(false);
                    await verifyBoundary(ct).ConfigureAwait(false);
                }
                await ExecuteCommandAsync(connection, transaction, sql, ct).ConfigureAwait(false);
                await transaction.ReleaseAsync(Savepoint, ct).ConfigureAwait(false);
                return true;
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
            {
                // Only dependent objects justify trying another ordering within the transaction.
                await transaction.RollbackAsync(Savepoint, ct).ConfigureAwait(false);
                await transaction.ReleaseAsync(Savepoint, ct).ConfigureAwait(false);
                return false;
            }
        }
    }

    private static async Task<IReadOnlyList<Target[]>> ForeignKeyComponentsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long namespaceOid, Target[] targets, CancellationToken ct)
    {
        if (targets.Length > MaxObjects) throw new InvalidOperationException("Too many objects to clean up in one schema.");
        var indexes = targets.Select((target, index) => (target.Oid, Index: index)).ToDictionary(pair => pair.Oid, pair => pair.Index);
        var forward = targets.Select(_ => new List<int>()).ToArray();
        var reverse = targets.Select(_ => new List<int>()).ToArray();
        await using (var command = Command(connection, transaction, """
            SELECT c.conrelid::bigint,c.confrelid::bigint
            FROM pg_constraint c JOIN pg_class child ON child.oid=c.conrelid JOIN pg_class parent ON parent.oid=c.confrelid
            WHERE c.contype='f' AND child.relnamespace=@ns::oid AND parent.relnamespace=@ns::oid
            ORDER BY c.oid LIMIT 16385
            """, namespaceOid))
        {
            var count = 0;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (++count > MaxForeignKeyEdges) throw new InvalidOperationException("Too many foreign key dependencies to plan schema cleanup.");
                if (!indexes.TryGetValue(reader.GetInt64(0), out var child) || !indexes.TryGetValue(reader.GetInt64(1), out var parent))
                    continue;
                forward[child].Add(parent);
                reverse[parent].Add(child);
            }
        }
        // The intersection of forward and backward reachability gives one strongly connected component.
        var remaining = Enumerable.Repeat(true, targets.Length).ToArray();
        var result = new List<Target[]>();
        for (var pivot = 0; pivot < targets.Length; pivot++)
        {
            ct.ThrowIfCancellationRequested();
            if (!remaining[pivot]) continue;
            var ahead = Reachable(pivot, forward);
            var behind = Reachable(pivot, reverse);
            var component = new List<Target>();
            for (var index = 0; index < targets.Length; index++)
                if (remaining[index] && ahead[index] && behind[index])
                {
                    remaining[index] = false;
                    component.Add(targets[index]);
                }
            result.Add(component.ToArray());
        }
        return result;

        bool[] Reachable(int pivot, IReadOnlyList<List<int>> graph)
        {
            var seen = new bool[targets.Length];
            var queue = new Queue<int>();
            seen[pivot] = true;
            queue.Enqueue(pivot);
            while (queue.TryDequeue(out var node))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var next in graph[node])
                    if (remaining[next] && !seen[next])
                    {
                        seen[next] = true;
                        queue.Enqueue(next);
                    }
            }
            return seen;
        }
    }

    private static async Task<List<Target>> InventoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long namespaceOid, CancellationToken ct)
    {
        await using (var unknown = Command(connection, transaction, """
            SELECT EXISTS (SELECT 1 FROM pg_depend d
              WHERE d.refclassid='pg_namespace'::regclass AND d.refobjid=@ns::oid
                AND d.classid NOT IN ('pg_class'::regclass,'pg_type'::regclass,'pg_proc'::regclass,
                  'pg_constraint'::regclass,'pg_attrdef'::regclass,'pg_trigger'::regclass,'pg_rewrite'::regclass,'pg_policy'::regclass))
            """, namespaceOid))
            if (await unknown.ExecuteScalarAsync(ct).ConfigureAwait(false) is not false)
                throw new InvalidOperationException("The schema contains an unsupported dependency.");
        var result = new List<Target>();
        var objects = 0;
        await using (var relations = Command(connection, transaction, """
            SELECT c.oid::bigint,c.relname,c.relkind::text,c.relispartition,
                   c.relowner=(SELECT oid FROM pg_roles WHERE rolname=current_user),
                   EXISTS (SELECT 1 FROM pg_index i JOIN pg_class parent ON parent.oid=i.indrelid
                     WHERE i.indexrelid=c.oid AND parent.relnamespace=@ns::oid),
                   EXISTS (SELECT 1 FROM pg_type t WHERE t.typrelid=c.oid AND t.typtype='c' AND t.typnamespace=@ns::oid)
            FROM pg_class c WHERE c.relnamespace=@ns::oid ORDER BY c.oid LIMIT 4097
            """, namespaceOid))
        {
            await using var reader = await relations.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                Count();
                if (!reader.GetBoolean(4) || reader.GetBoolean(3)) Refuse();
                var kind = reader.GetString(2) switch
                {
                    "r" => Kind.Table, "v" => Kind.View, "S" => Kind.Sequence,
                    "i" when reader.GetBoolean(5) => (Kind?)null,
                    "c" when reader.GetBoolean(6) => null,
                    _ => throw new InvalidOperationException("The schema contains an unsupported relation."),
                };
                if (kind is not null) result.Add(new(kind.Value, reader.GetInt64(0), reader.GetString(1)));
            }
        }
        await using (var routines = Command(connection, transaction, """
            SELECT p.oid::bigint,p.proname,p.prokind::text,pg_get_function_identity_arguments(p.oid),
                   p.proowner=(SELECT oid FROM pg_roles WHERE rolname=current_user)
            FROM pg_proc p WHERE p.pronamespace=@ns::oid ORDER BY p.oid LIMIT 4097
            """, namespaceOid))
        {
            await using var reader = await routines.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                Count();
                if (!reader.GetBoolean(4) || reader.IsDBNull(3)) Refuse();
                var kind = reader.GetString(2) switch
                {
                    "f" => Kind.Function, "p" => Kind.Procedure,
                    _ => throw new InvalidOperationException("The schema contains an unsupported routine."),
                };
                result.Add(new(kind, reader.GetInt64(0), reader.GetString(1), reader.GetString(3)));
            }
        }
        await using (var types = Command(connection, transaction, """
            SELECT t.oid::bigint,t.typname,t.typtype::text,
                   t.typowner=(SELECT oid FROM pg_roles WHERE rolname=current_user),
                   EXISTS (SELECT 1 FROM pg_type parent WHERE parent.oid=t.typelem AND parent.typarray=t.oid
                     AND parent.typnamespace=@ns::oid),
                   EXISTS (SELECT 1 FROM pg_class r WHERE r.oid=t.typrelid AND r.relnamespace=@ns::oid
                     AND r.relkind IN ('r','v')),
                   EXISTS (SELECT 1 FROM pg_class r WHERE r.oid=t.typrelid AND r.relnamespace=@ns::oid AND r.relkind='c')
            FROM pg_type t WHERE t.typnamespace=@ns::oid ORDER BY t.oid LIMIT 4097
            """, namespaceOid))
        {
            await using var reader = await types.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                Count();
                if (!reader.GetBoolean(3)) Refuse();
                if (reader.GetBoolean(4) || reader.GetString(2) == "c" && reader.GetBoolean(5)) continue;
                var kind = reader.GetString(2) switch
                {
                    "e" => Kind.Type, "d" => Kind.Domain, "c" when reader.GetBoolean(6) => Kind.Type,
                    _ => throw new InvalidOperationException("The schema contains an unsupported type."),
                };
                result.Add(new(kind, reader.GetInt64(0), reader.GetString(1)));
            }
        }
        return result;

        void Count() { if (++objects > MaxObjects) Refuse(); }
        static void Refuse() => throw new InvalidOperationException("The schema exceeds the cleanup limits or contains an unsupported object.");
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, long ns)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ns", ns);
        return command;
    }

    private static async Task ExecuteCommandAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
