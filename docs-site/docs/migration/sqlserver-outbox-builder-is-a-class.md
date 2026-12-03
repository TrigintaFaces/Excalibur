---
title: ISqlServerOutboxBuilder is now a sealed class
sidebar_label: SQL Server outbox builder
description: The ISqlServerOutboxBuilder interface is replaced by the sealed SqlServerOutboxBuilder class. If you configure the outbox with a lambda, nothing changes. If you named the interface explicitly, change the type name.
---

# `ISqlServerOutboxBuilder` is now a sealed class

`ISqlServerOutboxBuilder` is removed. The type you receive in the `UseSqlServer` callback is now the
sealed class `SqlServerOutboxBuilder`, in the same namespace, with the same members and the same names.

## If you configure with a lambda, there is nothing to do

```csharp
outbox.UseSqlServer(sql => sql
    .ConnectionString(connectionString)
    .SchemaName("Messaging")
    .TableName("OutboxMessages"));
```

The parameter type is inferred, so this compiles unchanged. This is how almost all configuration is
written, and it is unaffected.

## If you named the interface explicitly, change the type name

```csharp
// before
void Configure(Action<ISqlServerOutboxBuilder> configure) { ... }
ISqlServerOutboxBuilder b = ...;

// after
void Configure(Action<SqlServerOutboxBuilder> configure) { ... }
SqlServerOutboxBuilder b = ...;
```

A mechanical rename. No member changed name, signature or behaviour.

## If you implemented the interface, you can no longer do so — and that is the point

This is the one case that loses a capability, so here is the reasoning rather than just the instruction.

**The interface could not be implemented correctly.** Three of its members shipped as extension methods
whose bodies cast the receiver to the framework's own internal implementation, so an implementation you
wrote compiled and then threw `InvalidCastException` from inside framework code, naming a type you cannot
reference. That cast is gone, but the deeper problem remained: the builder's state is internal by design,
so any extension over the interface either casts to our type or forces that state public.

**And the type has an invariant a class can hold and an interface cannot.** At most one connection source
may be configured — `ConnectionString`, `ConnectionFactory`, `ConnectionStringName` and
`BindConfiguration` are mutually exclusive, last call wins. The class enforces this structurally: each of
the four clears the other three in the same statement sequence, so no call order can leave two set. An
interface can only *describe* that in prose, and a second implementation satisfies every signature while
leaving two sources configured. The framework then resolves them in **priority order**, not by your last
call — so a both-set state silently selects a connection source you did not ask for, with nothing to
report it.

So the interface advertised a substitutability it could not honour. A sealed class makes the broken state
inexpressible instead of merely unlikely.

**If you were implementing it to decorate or intercept configuration**, configure inside the callback
instead — you have the same members there — or register your own `IOutboxStore` if you need to replace
the store rather than its configuration. `IOutboxStore` ships a conformance test kit, so you can prove
your implementation satisfies the contract; see the provider extension points page.

## Why now

The published API freezes at `10.0.0-rc.1`, after which removing a published type is reserved for a new
major line. Replacing an interface that cannot be implemented correctly was available only before the
freeze.
