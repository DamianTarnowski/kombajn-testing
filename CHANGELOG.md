# Release notes

## 0.1.0-preview.1

The first public preview includes two independent packages for .NET 10 and .NET 11.

- **Kombajn.Scenarios** runs ordered operations on fresh state, checks invariants and reduces a failure while preserving its rule and failure key.
- **Kombajn.Postgres.SchemaPool** leases schemas in one existing test database. It inspects migration history and rolls back transactional cleanup when an external dependency blocks removal.

The [examples](README.md#run-the-examples-as-package-consumers) cover replay, simultaneous schema leases and EF Core migrations. The [usage guide](USAGE.md) describes the limits of each approach.

The API may change before the first stable release.
