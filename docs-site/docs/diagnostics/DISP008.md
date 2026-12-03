---
title: DISP008 — A stored domain event must declare its message name
description: A concrete IDomainEvent in a project that references event sourcing has no [MessageName]; appending it to an event store fails at run time.
---

# DISP008: A Stored Domain Event Must Declare Its Message Name

| Property | Value |
|----------|-------|
| **Diagnostic ID** | DISP008 |
| **Title** | A stored domain event must declare its message name |
| **Category** | Excalibur.Dispatch.Compatibility |
| **Severity** | Warning |
| **Enabled by default** | Yes |
| **Code fix** | No |

## Cause

A non-abstract class or struct implements `IDomainEvent` and carries no `[MessageName]` attribute, in a
project that references event sourcing (the compilation can see `Excalibur.EventSourcing.IEventStore`).

An event is stored under the name it declares, never under a name derived from its type. A derived name
embeds the namespace and assembly, so moving or renaming the type would make every event already stored
unreadable. Appending an event with no declared name therefore throws `InvalidOperationException`.

The attribute is not inherited: a name on a base class does not name a derived event.

## Why a build-time diagnostic

The same condition is checked when the application starts, by enumerating the types in the assemblies
that hold your registered events. A trimmed or Native AOT application cannot enumerate an assembly's
types completely, so that check can report less than it should there. This diagnostic does not depend on
what survives trimming.

## Examples

### Non-compliant

```csharp
// Warning DISP008: 'OrderPlaced' implements IDomainEvent but declares no [MessageName] ...
public sealed record OrderPlaced(Guid OrderId) : DomainEvent;
```

### Compliant

```csharp
[MessageName("order-placed")]
public sealed record OrderPlaced(Guid OrderId) : DomainEvent;
```

A generic event declares the name on its definition, and each construction composes its own name from it:

```csharp
[MessageName("changed")]
public sealed record Changed<T>(T Value) : DomainEvent;
```

## How to Fix

Add `[MessageName("...")]` to the type. Choose the name once: it is the event's permanent stored
identity. To rename later, declare the new name and keep the old one with `[MessageNameAlias]`.

## What this diagnostic does not cover

- A project that dispatches events in process and does not reference event sourcing is not analyzed. An
  event that is never stored or sent over a transport does not need a name.
- A contracts library that declares events without referencing event sourcing is not analyzed either. The
  start-up check and the run-time exception still apply in the application that stores them.

## When to Suppress

Suppress on a type that implements `IDomainEvent` but is never appended to an event store or sent over a
transport, such as a test double. Prefer not implementing `IDomainEvent` on a type that is not an event.

## See Also

- [Domain Events](../event-sourcing/domain-events.md)
