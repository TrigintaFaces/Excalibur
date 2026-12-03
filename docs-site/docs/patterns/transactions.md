---
sidebar_position: 13
title: Transactions
description: How handlers participate in transactions using TransactionMiddleware
---

# Transactions

The `TransactionMiddleware` wraps handler execution in a `System.Transactions.TransactionScope`, providing automatic commit/rollback behavior for command handlers.

`UseTransaction()` is all a host needs to call. It adds the middleware and registers the transaction
service the middleware uses, so the host starts with nothing else registered.

## Quick Start

```csharp
// Register connection factory
services.AddSingleton<Func<SqlConnection>>(() => new SqlConnection(connectionString));

// Configure pipeline
services.AddDispatch(dispatch =>
{
    dispatch.UseTransaction();
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});
```

## How It Works

1. `TransactionMiddleware` creates a `TransactionScope` before calling the handler. The scope flows
   across `await`, so it is still ambient after the handler's first asynchronous call.
2. A connection the handler **opens** inside the scope enlists in the ambient transaction. Enlistment is
   performed by the ADO.NET provider when the connection opens, so a connection opened before the
   handler ran does not take part.
3. On handler success, the middleware commits the transaction
4. On exception, or when the handler returns a failed result, the middleware rolls back the transaction

### Which connections take part

| Provider | Enlists in the ambient transaction |
|----------|-----------------------------------|
| `Microsoft.Data.SqlClient` | Yes, by default. The `Enlist` connection-string keyword controls it and defaults to `true`. |
| `Npgsql` | Yes, by default. The `Enlist` connection-string parameter controls it and defaults to `true`. |

Both are exercised against a real server by the framework's own tests: two connections opened one after
the other in one handler commit together and roll back together. Opening a second connection to the same
database after closing the first stays a local transaction. Two connections open at the same time, or
connections to two different databases, make the transaction a distributed one, which needs a
transaction coordinator and is not available on every platform; prefer the [outbox](./outbox) for work
that spans systems.

A resource that does not enlist in `System.Transactions` is not rolled back: an HTTP call, a message
already sent to a broker, a store whose client has no such support.

### Supplying your own transaction service

Register your own `ITransactionService`, before or after `AddDispatch`, and it is used instead:

```csharp
services.AddSingleton<ITransactionService, MyTransactionService>();
```

`BeginTransactionAsync` returns the `ITransaction` the middleware commits when the handler succeeds and
rolls back when it does not.

```
TransactionMiddleware [begin TransactionScope]
    |
    v
  Handler
    [DataRequest 1 -- auto-enlists]
    [DataRequest 2 -- auto-enlists]
    |
    v
TransactionMiddleware [commit on success / rollback on exception]
```

## Handler Example

```csharp
public sealed class TransferFundsHandler : IActionHandler<TransferFunds>
{
    private readonly Func<SqlConnection> _connectionFactory;

    public TransferFundsHandler(Func<SqlConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async ValueTask HandleAsync(TransferFunds command, IMessageContext context, CancellationToken cancellationToken)
    {
        // Debit source -- auto-enlists in ambient TransactionScope
        using (var connection = _connectionFactory())
        {
            var debit = new DebitAccount(command.FromAccountId, command.Amount);
            await connection.Ready().ResolveAsync(debit).ConfigureAwait(false);
        }

        // Credit destination -- same transaction
        using (var connection = _connectionFactory())
        {
            var credit = new CreditAccount(command.ToAccountId, command.Amount);
            await connection.Ready().ResolveAsync(credit).ConfigureAwait(false);
        }

        // Both operations commit or roll back together
    }
}
```

## Transaction Scope

`TransactionMiddleware` only wraps **Action** messages (commands). Events are read-only notifications and are not wrapped in transactions.

### Configuring Isolation Level

Use the `[Transaction]` attribute on your command to override the default isolation level:

```csharp
[Transaction(IsolationLevel = IsolationLevel.Serializable, TimeoutSeconds = 60)]
public sealed class TransferFunds : IDispatchMessage { }
```

### Bypassing Transactions

Use `[NoTransaction]` to opt out a specific command:

```csharp
[NoTransaction]
public sealed class LogActivity : IDispatchMessage { }
```

## Pipeline Ordering

When combining with other middleware, place `UseTransaction()` after validation but before inbox/outbox:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseSecurityStack();    // Auth first
    dispatch.UseResilienceStack();  // Timeout/retry/circuit breaker
    dispatch.UseValidationStack();  // Validate before transaction
    dispatch.UseTransaction();      // Transaction wraps handler + inbox + outbox
    dispatch.UseInbox();            // Idempotency inside transaction
    dispatch.UseOutbox();           // Outbox inside transaction
});
```

This ensures inbox deduplication and outbox writes participate in the same transaction as the handler's state changes.

## Key Principles

| Principle | Guidance |
|-----------|----------|
| No manual transactions | Do not create `SqlTransaction` manually -- use `TransactionMiddleware` |
| Factory connections | Connections from `Func<SqlConnection>` auto-enlist in `TransactionScope` |
| Atomic handlers | Multiple `DataRequest` operations within a handler are atomic |
| Actions only | Transactions apply to commands, not events |

## See Also

- [Outbox Pattern](./outbox) -- Reliable messaging within transactions
- [Inbox Pattern](./inbox) -- Idempotent processing within transactions
