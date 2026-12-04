---
sidebar_position: 3
title: Custom Middleware
description: Create custom middleware for your specific cross-cutting concerns
---

# Custom Middleware

Create custom middleware to implement cross-cutting concerns specific to your application.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [pipeline concepts](../pipeline/index.md) and [built-in middleware](./built-in.md)

## Basic Structure

```csharp
public class MyMiddleware : IDispatchMiddleware
{
    private readonly IMyService _service;

    public MyMiddleware(IMyService service)
    {
        _service = service;
    }

    // Optional: specify pipeline stage
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken cancellationToken)
    {
        // Pre-processing logic

        // Call next middleware
        var result = await next(message, context, cancellationToken);

        // Post-processing logic

        return result;
    }
}
```

## Registration

```csharp
services.AddDispatch(options =>
{
    options.ConfigurePipeline("Default", pipeline =>
    {
        pipeline.Use<MyMiddleware>();
    });
});

// The middleware is automatically registered in DI
// Or register explicitly:
services.AddScoped<MyMiddleware>();
```

## Common Patterns

### Timing and Metrics

```csharp
using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;

public class TimingMiddleware : IDispatchMiddleware
{
    private readonly ILogger<TimingMiddleware> _logger;
    private readonly Histogram<double> _duration;

    public TimingMiddleware(ILogger<TimingMiddleware> logger, IMeterFactory meterFactory)
    {
        _logger = logger;

        // Create the Meter once, from the injected factory, rather than per message.
        _duration = meterFactory.Create("Contoso.Orders.Dispatch")
            .CreateHistogram<double>("dispatch.message.duration", unit: "ms");
    }

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Logging;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        var messageType = message.GetType().Name;
        var sw = Stopwatch.StartNew();

        try
        {
            var result = await next(message, context, ct);
            sw.Stop();

            _logger.LogInformation(
                "{MessageType} completed in {Duration}ms",
                messageType, sw.ElapsedMilliseconds);

            RecordMetric(messageType, sw.ElapsedMilliseconds, success: true);
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "{MessageType} failed after {Duration}ms", messageType, sw.ElapsedMilliseconds);
            RecordMetric(messageType, sw.ElapsedMilliseconds, success: false);
            throw;
        }
    }

    private void RecordMetric(string messageType, double milliseconds, bool success) =>
        _duration.Record(
            milliseconds,
            new KeyValuePair<string, object?>("message.type", messageType),
            new KeyValuePair<string, object?>("success", success));
}
```

### Context Enrichment

```csharp
public class CorrelationMiddleware : IDispatchMiddleware
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        // Ensure correlation ID exists
        if (string.IsNullOrEmpty(context.CorrelationId))
        {
            context.CorrelationId = Guid.NewGuid().ToString();
        }

        // Add to activity for distributed tracing
        Activity.Current?.SetTag("correlation.id", context.CorrelationId);

        // Add to log scope
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = context.CorrelationId
        }))
        {
            return await next(message, context, ct);
        }
    }
}
```

### Tenant Resolution

```csharp
// IEstablishesTenantContext is not decoration. It is how the framework knows this middleware
// opens the ambient tenant scope, so it can REFUSE at startup any pipeline that would run a
// tenant-READING middleware before this one. Omit it and that refusal silently does not apply to
// your pipeline -- you get no error, and a reader ordered too early sees no tenant at runtime.
public class TenantMiddleware : IDispatchMiddleware, IEstablishesTenantContext
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        // The tenant is carried on the message's identity feature, stamped upstream
        // by TenantIdentityMiddleware. Note that it derives from a transport header
        // (X-Tenant-ID) by default: the ambient scope below selects the partition every
        // tenant-aware store reads, so authorise the tenant before trusting it here.
        var tenantId = context.GetTenantId();

        if (string.IsNullOrEmpty(tenantId))
        {
            throw new TenantRequiredException();
        }

        // Establish the ambient tenant for the whole downstream handler chain, so
        // ITenantContext and every tenant-aware store see it without extra plumbing.
        using (TenantContextHolder.BeginScope(tenantId))
        using (var scope = context.RequestServices.CreateScope())
        {
            var tenantDb = scope.ServiceProvider.GetRequiredService<ITenantDatabase>();
            tenantDb.SetTenant(tenantId);

            return await next(message, context, ct);
        }
    }
}
```

#### Declaring the other half: a middleware that READS the tenant

A middleware that depends on the ambient tenant declares `IRequiresTenantContext`:

```csharp
// Declaring this gets you a STARTUP failure if this middleware would run before the establisher,
// instead of a silent read of "no tenant" on every message at runtime.
public class TenantAuditMiddleware : IDispatchMiddleware, IRequiresTenantContext
{
    // LATER than the establisher's PreProcessing. Middleware execute in ASCENDING stage order,
    // so a reader needs a HIGHER stage than the middleware that establishes the scope.
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        var tenant = context.RequestServices.GetRequiredService<ITenantContext>();
        // ... audit under the ambient tenant, which is guaranteed to be established by now
        return await next(message, context, ct);
    }
}
```

**Why both markers matter.** With both declared, a pipeline that would run the reader before the
establisher fails when the pipeline is first resolved, naming both concrete types. With either one
missing, the check finds nothing to enforce and stays silent — and a tenant-reading middleware that
runs outside the ambient scope observes **no tenant**. It raises no error and writes no log, so a
tenant-scoped read returns the untenanted result rather than failing. The symptom is wrong data, not
an outage.

The two markers are the only way your own middleware participates in this. The framework cannot infer
which of your types read or establish tenancy.


### Audit Logging

```csharp
public class AuditMiddleware : IDispatchMiddleware
{
    private readonly IAuditLogger _auditLogger;

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PostProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        var startTime = DateTime.UtcNow;

        var result = await next(message, context, ct);

        // Only audit mutations (actions)
        if (message is IDispatchAction action)
        {
            await _auditLogger.LogAsync(new AuditEntry
            {
                MessageType = message.GetType().Name,
                // IDispatchMessage is a marker: the id lives on the context.
                MessageId = context.MessageId,
                UserId = context.GetUserId(),
                TenantId = context.GetTenantId(),
                Timestamp = startTime,
                Duration = DateTime.UtcNow - startTime,
                Success = result.Succeeded,
                ErrorMessage = result.ErrorMessage
            }, ct);
        }

        return result;
    }
}
```

### Rate Limiting

```csharp
public class RateLimitMiddleware : IDispatchMiddleware
{
    private readonly IRateLimiter _limiter;

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.RateLimiting;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        var clientId = context.GetItem<string>("ClientId") ?? "anonymous";
        var messageType = message.GetType().Name;

        var lease = await _limiter.AcquireAsync(
            $"{clientId}:{messageType}",
            ct);

        if (!lease.IsAcquired)
        {
            return MessageResult.Failed(new RateLimitExceededError
            {
                RetryAfter = lease.RetryAfter
            });
        }

        try
        {
            return await next(message, context, ct);
        }
        finally
        {
            lease.Dispose();
        }
    }
}
```

### Circuit Breaker

```csharp
public class CircuitBreakerMiddleware : IDispatchMiddleware
{
    private readonly ICircuitBreakerPolicy _circuitBreaker;

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate next,
        CancellationToken ct)
    {
        var circuitKey = message.GetType().Name;

        if (!_circuitBreaker.IsAllowed(circuitKey))
        {
            return MessageResult.Failed(new CircuitOpenError
            {
                RecoveryTime = _circuitBreaker.GetRecoveryTime(circuitKey)
            });
        }

        try
        {
            var result = await next(message, context, ct);

            if (result.Succeeded)
                _circuitBreaker.RecordSuccess(circuitKey);
            else
                _circuitBreaker.RecordFailure(circuitKey);

            return result;
        }
        catch (Exception)
        {
            _circuitBreaker.RecordFailure(circuitKey);
            throw;
        }
    }
}
```

## Accessing Request Data

### From Message

```csharp
public async ValueTask<IMessageResult> InvokeAsync(
    IDispatchMessage message,
    IMessageContext context,
    DispatchRequestDelegate next,
    CancellationToken ct)
{
    // Type check
    if (message is CreateOrderAction order)
    {
        // Access message properties
        var customerId = order.CustomerId;
    }

    // Check message kind by the dispatch interface it implements
    if (message is IDispatchEvent)
    {
        // Handle event-specific logic
    }
}
```

### From Context

```csharp
// Read core properties (direct on interface)
var correlationId = context.CorrelationId;

// Read cross-cutting concerns via feature extensions
var userId = context.GetUserId();
var tenantId = context.GetTenantId();

// Read custom items from dictionary
var tenant = context.GetItem<Tenant>("CurrentTenant");

// Write custom values to Items dictionary
context.SetItem("ProcessingStarted", DateTime.UtcNow);
context.SetItem("RequestSource", "API");

// Access scoped services
var db = context.RequestServices.GetRequiredService<IDbConnection>();
```

## Error Handling

### Returning Errors

```csharp
public async ValueTask<IMessageResult> InvokeAsync(...)
{
    if (!IsValid(message))
    {
        return MessageResult.Failed(
            MessageProblemDetails.ValidationError("Field: Error message"));
    }

    if (!IsAuthorized(context))
    {
        return MessageResult.Failed("Access denied");
    }

    return await next(message, context, ct);
}
```

### Wrapping Exceptions

```csharp
public async ValueTask<IMessageResult> InvokeAsync(...)
{
    try
    {
        return await next(message, context, ct);
    }
    catch (ExternalServiceException ex)
    {
        _logger.LogError(ex, "External service failed");
        return MessageResult.Failed(new ExternalServiceError(ex.Message));
    }
}
```

## Testing Middleware

```csharp
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Testing;

using FakeItEasy;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

using Shouldly;

using Xunit;

public sealed record TestAction : IDispatchAction;

public class TimingMiddlewareTests
{
    [Fact]
    public async Task Logs_Duration_For_Successful_Request()
    {
        // Arrange
        var logger = new FakeLogger<TimingMiddleware>();

        // TimingMiddleware creates its histogram from the factory, so the fake must return a real Meter.
        var meterFactory = A.Fake<IMeterFactory>();
        using var meter = new Meter("Contoso.Orders.Dispatch.Tests");
        A.CallTo(() => meterFactory.Create(A<MeterOptions>._)).Returns(meter);

        var middleware = new TimingMiddleware(logger, meterFactory);

        var message = new TestAction();
        // MessageContext takes the message and an IServiceProvider, so build it with the testing
        // builder from Excalibur.Dispatch.Testing rather than constructing it directly.
        var context = new MessageContextBuilder().Build();
        var next = A.Fake<DispatchRequestDelegate>();
        A.CallTo(() => next(message, context, A<CancellationToken>._))
            .Returns(MessageResult.Success());

        // Act
        await middleware.InvokeAsync(message, context, next, CancellationToken.None);

        // Assert
        var record = logger.Collector.GetSnapshot().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Information);
        record.Message.ShouldContain("completed in");
    }
}
```

## Gotchas and Common Mistakes

### Middleware runs for every dispatch -- including nested calls

If you call `DispatchAsync` inside a handler, the resulting child dispatch goes through the full pipeline again. This means your middleware will execute twice (once for the parent, once for the child). Design middleware to be re-entrant and avoid side effects that should only happen once per top-level request.

**The mistake:** A logging middleware that writes an audit entry on every `InvokeAsync` -- nested dispatches create duplicate audit records.

**Correct approach:** Check `context.CausationId` to distinguish top-level dispatches from child dispatches, or use the `DispatchMiddlewareStage` to control when middleware fires.

### Always call `next()` unless short-circuiting

Forgetting to call `next(message, context, cancellationToken)` silently swallows the rest of the pipeline and the handler never executes:

```csharp
public async ValueTask<IMessageResult> InvokeAsync(
    IDispatchMessage message,
    IMessageContext context,
    DispatchRequestDelegate next,
    CancellationToken ct)
{
    // Pre-processing...

    // Wrong: forgot to call next -- handler never runs!
    // return MessageResult.Success();

    // Correct: always call next unless intentionally short-circuiting
    return await next(message, context, ct);
}
```

Only skip `next()` when you intentionally want to short-circuit (e.g., returning a validation error or a cached result).

### Don't modify the message -- use context instead

`IDispatchMessage` is the caller's data. Mutating it can cause subtle bugs especially when the same message instance is reused. Store request-scoped data in `IMessageContext.Items` instead:

```csharp
// Wrong: modifying the message
// ((MyAction)message).EnrichedField = "value";

// Correct: use context items
context.SetItem("EnrichedField", "value");
```

## Best Practices

| Practice | Recommendation |
|----------|----------------|
| Dependencies | Use constructor injection |
| Stage | Always specify a stage for ordering |
| Async | Use async/await properly |
| Exceptions | Catch and convert to results |
| Context | Don't modify message, use context |
| Disposal | Implement IAsyncDisposable if needed |

## Next Steps

- [Built-in Middleware](built-in.md) — Reference implementations
- [Validation](validation.md) — Input validation patterns

## See Also

- [Built-in Middleware](built-in.md) - Reference implementations for logging, validation, authorization, caching, and more
- [Middleware Overview](index.md) - Introduction to middleware concepts, stages, and registration
- [Pipeline Profiles](../pipeline/profiles.md) - Configure named pipeline profiles with different middleware stacks
