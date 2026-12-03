---
title: Provider builder methods moved onto their interfaces
sidebar_label: Builder methods moved
description: Twenty-two methods across seven provider builders were published as extension methods whose bodies cast the receiver to an internal type, so a consumer's own implementation of the public interface threw InvalidCastException. They are now interface members. If you only call them, nothing changes.
---

# Provider builder methods moved onto their interfaces

Seven provider packages published some of their builder methods as **extension methods on the public
builder interface**, and each body cast the receiver to the package's own internal implementation:

```csharp
// before -- the published shape
public static ISqlServerOutboxBuilder CommandTimeout(this ISqlServerOutboxBuilder builder, TimeSpan timeout)
{
    ArgumentNullException.ThrowIfNull(builder);
    return ((SqlServerOutboxBuilder)builder).CommandTimeout(timeout);   // internal type
}
```

The interface is public, so it is implementable. The cast was therefore a **precondition the signature did
not state**: your own implementation satisfied the compiler and then threw `InvalidCastException` at
runtime, from inside our code, naming a type you cannot reference.

These methods became **members of the interface**, which removed the cast. Each of those interfaces has
since gone one step further and become a **sealed class**, so a foreign implementation — the state that
made the cast fail — is no longer expressible at all. The note below says what that means for you.

:::note † Every interface on this page has since been replaced by a sealed class
`ISqlServerOutboxBuilder`, `IPostgresOutboxBuilder`, `IOracleOutboxBuilder`, `IKafkaConsumerBuilder`,
`IKafkaProducerBuilder`, `IDynamoDbCdcBuilder` and `IMongoDbCdcBuilder` no longer exist. Their
members live on the sealed classes named above — same namespace, same member names, same signatures — so
everything this page describes is still there and only the type name changed. Configuration written as a
lambda is unaffected, because the parameter type is inferred. See
[SQL Server outbox builder](sqlserver-outbox-builder-is-a-class.md) for the reasoning, which applies to
all seven. The code sample at the top of this page is kept as it was deliberately: it shows the shape
being corrected, not the shape to write.
:::

## If you only CALL these methods, there is nothing to do

```csharp
outbox.UseSqlServer(sql => sql
    .ConnectionString(connectionString)
    .CommandTimeout(TimeSpan.FromSeconds(30))     // unchanged
    .DefaultBatchSize(250));                      // unchanged
```

Call syntax is identical — an extension method and an instance method are invoked the same way. This is a
binary-breaking but source-compatible change, so a rebuild is all that is required.

## If you IMPLEMENT one of these interfaces, you now implement the moved members

This is the case the change exists for. Your implementation previously compiled and threw at runtime; it
now fails to compile until the members are present, which is the error arriving at the time you can act
on it.

| Interface | Members moved onto it |
| --- | --- |
| `SqlServerOutboxBuilder` † | `CommandTimeout`, `UseRowLocking`, `DefaultBatchSize` |
| `PostgresOutboxBuilder` † | `CommandTimeout`, `ReservationTimeout`, `MaxAttempts` |
| `OracleOutboxBuilder` † | `CommandTimeout`, `ReservationTimeout`, `MaxAttempts`, `WorkerConnectionFactory` |
| `KafkaConsumerBuilder` † | `AutoCommitInterval`, `MaxPollInterval`, `MaxBatchSize` |
| `KafkaProducerBuilder` † | `EnableTransactions`, `LingerMs`, `BatchSize` |
| `DynamoDbCdcBuilder` † | `MaxBatchSize`, `PollInterval`, `WithStateStore` |
| `MongoDbCdcBuilder` † | `BatchSize`, `ReconnectInterval`, `WithStateStore` |

Signatures are unchanged apart from losing the `this` receiver, so the body you need is the one you would
have written anyway.

## The removed types

Each package's `…BuilderExtensions` class is removed, because every method it held is now an interface
member. If you referenced one **by name** — rather than calling its methods as extensions — that
reference no longer resolves.

| Removed | Call the members on the interface instead |
| --- | --- |
| `SqlServerOutboxBuilderExtensions` | `SqlServerOutboxBuilder` † |
| `PostgresOutboxBuilderExtensions` | `PostgresOutboxBuilder` † |
| `OracleOutboxBuilderExtensions` | `OracleOutboxBuilder` † |
| `KafkaConsumerBuilderExtensions` | `KafkaConsumerBuilder` † |
| `KafkaProducerBuilderExtensions` | `KafkaProducerBuilder` † |
| `DynamoDbCdcBuilderExtensions` | `DynamoDbCdcBuilder` † |
| `MongoDbCdcBuilderExtensions` | `MongoDbCdcBuilder` † |

## One behaviour change worth naming

`OracleOutboxBuilder.WorkerConnectionFactory` did not cast blindly — it type-tested and threw
`ArgumentException` with a message saying it required the framework's own builder. That exception can no
longer occur, because the member is now part of the contract every implementation satisfies. If you were
catching it, the `catch` is dead code.

## Why now

The published API freezes at `10.0.0-rc.1`. After that, adding a member to a published interface is a
breaking change reserved for a new major line, so moving these was available only before the freeze.
