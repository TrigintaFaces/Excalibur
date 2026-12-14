# DDD with event sourcing

Run `dotnet restore`, then follow the database step below before starting the application.

## Before the first run: create the event-store schema

This template persists aggregates as events, so the event store's tables must exist before the
first append. **A scaffolded project builds and starts without them and then fails the first time
it saves an aggregate** — the store reports that the event-store schema script has not been run.

Pick the row for the database option you scaffolded with:

| Option | What to do |
| --- | --- |
| In-memory | Nothing. The in-memory store needs no schema and is for development only — its contents are lost when the process exits. |
| SQL Server | Create the database, then apply `001_CreateEventStoreSchema.sql` from the `Excalibur.EventSourcing.SqlServer` package. |
| PostgreSQL | Create the database, then apply `002_CreateEventStoreSchema.sql` from the `Excalibur.EventSourcing.Postgres` package. |

**Note the file numbers differ between the two providers** — the event-store script is `001` for
SQL Server and `002` for PostgreSQL, because each package numbers its own scripts independently.
Apply the one named above, not the one with the matching number.

The scripts ship inside the provider package that `dotnet restore` already downloaded. To find
them, locate your package cache with `dotnet nuget locals global-packages --list` and look under
that provider package's `Scripts` folder.

This template configures the event store only. The other scripts in those packages cover
capabilities this template does not use — snapshots, subscription checkpoints, projections — and
you do not need them unless you add those features.

Then set the connection string the application reads:

```json
{
  "ConnectionStrings": {
    "EventStore": "<your connection string>"
  }
}
```

For production, apply the schema as a deployment step using migration credentials, rather than
granting the application rights to create its own tables.

## Writing domain events

Give each new domain event a distinct, stable event identifier. Stores reject repeated identifiers
within one append batch before any storage access. If an append is retried, keep its original
ordered events and identities — do not generate replacement identifiers to get past validation or
to resolve an uncertain commit, because that turns one logical change into two stored ones.

## What the template contains

- `Domain/Aggregates` — an `Order` aggregate raising and applying its own events
- `Domain/Events` — the events that aggregate stores
- `Domain/ValueObjects` — a `Money` value object
- `Application/Commands` and `Application/Queries` — dispatched messages and their handlers,
  registered by handler discovery
