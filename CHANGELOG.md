# Release notes

## 0.1.0-preview.2

- Run [a duplicate booking](demo/Booking.cs) from a checkout with one command. See the five steps, replay the two that matter, then verify the fix.
- Try [two xUnit migration tests](samples/XunitMigrations/README.md) in one disposable PostgreSQL database. The failure path also verifies schema cleanup.
- Each NuGet package now has an icon, a visual explanation and links to examples at this release.
- The library sources and direct dependencies are unchanged. Packaging checks API compatibility against the first preview.

## 0.1.0-preview.1

The first public preview includes two independent packages for .NET 10 and .NET 11.

- **Kombajn.Scenarios** runs ordered operations on fresh state, checks invariants and reduces a failure while preserving its rule and failure key.
- **Kombajn.Postgres.SchemaPool** leases schemas in one existing test database. It inspects migration history and rolls back transactional cleanup when an external dependency blocks removal.

The [examples](CONTRIBUTING.md#run-the-examples-as-package-consumers) cover replay, simultaneous schema leases and EF Core migrations. The [usage guide](USAGE.md) describes the limits of each approach.

The API may change before the first stable release.
