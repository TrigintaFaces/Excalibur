# Excalibur.Dispatch.AgentTools

Expose Excalibur.Dispatch commands and queries to an AI agent as `Microsoft.Extensions.AI` functions.

Every tool call is an ordinary dispatch through your pipeline. The middleware that applies to a direct dispatch of
a message (authorization, tenancy, validation, audit, retries) applies to the tool call, because the tool call
*is* a dispatch. The package runs trimmed and Native AOT with no run-time reflection.

## Install

```bash
dotnet add package Excalibur.Dispatch.AgentTools
```

## Smallest working example

```csharp
[AgentTool("transfer_funds", Description = "Moves money between two of the caller's accounts.")]
public sealed record TransferFunds(string FromAccount, string ToAccount, decimal Amount)
    : IDispatchAction<TransferReceipt>;

public sealed record TransferReceipt(string ConfirmationNumber);

[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
internal sealed partial class AppJson : JsonSerializerContext;

services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.AddAgentTools(tools =>
    {
        tools.AddDiscoveredTools();                    // generated: one call per [AgentTool] in this project
        tools.UseJsonTypeInfoResolver(AppJson.Default);
        tools.UseCallerResolver<MyCallerResolver>();   // where identity comes from; required
    });
});

// Hand the tools to whichever host runs your agent:
var catalog = provider.GetRequiredService<AgentToolCatalog>();
var options = new ChatOptions { Tools = [.. catalog.Tools] };
```

Your JSON context needs no options. The package builds its own strict contract over your types: camelCase names,
enums by member name, unknown arguments refused, missing arguments refused, `null` refused where the member is not
nullable. A model that omits `amount` gets `invalid_arguments` and nothing is dispatched.

## Identity

There is no default caller and no anonymous switch. You state where the caller comes from, and it is resolved
again for every invocation, in a service scope the package creates for that invocation:

```csharp
tools.UseCallerResolver((services, invocation, cancellationToken) =>
    ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(currentUser, tenantId: "acme")));
```

For ASP.NET Core, the `Excalibur.Dispatch.AgentTools.AspNetCore` package provides `tools.UseHttpContextCaller()`.

A resolver that returns `null`, throws or takes too long ends the call as `unauthenticated` with nothing dispatched.

## What the model receives

Every call returns one envelope:

| `status` | Meaning | What a model should do |
|---|---|---|
| `completed` | The handler ran. `result` holds its value, or `resultOmitted` says why it is not shown | Use the result. Never call again for the same request |
| `accepted` | The request is running in the background | Tell the user it is in progress. Do not call again |
| `duplicate`, `in_flight` | Your pipeline reported the request as already done or already running | Do not call again |
| `refused` | Nothing ran. `error.code` says why | Follow `retry` |
| `failed` | The handler declared a failure. `error.code` and `error.message` are your application's own | Follow `retry` |

`retry` is one of `never`, `later`, `after_fixing_arguments`. `reference` is the correlation id to look up in logs.

An unexpected exception is not returned as an envelope. The tool throws an exception that carries none of the
original text, and the original is logged with the same reference.

## Things this package does not do

- **It does not deduplicate tool calls.** A model, a host or a retry can deliver the same call twice. A handler
  whose effect must not repeat needs its own idempotency: an operation id in the message, checked by the handler.
- **Approval is a marker.** `RequiresApproval = true` hands the tool out as an approval-required function. A host
  that implements the first-party approval flow honours it. The tool cannot tell whether approval happened and
  does not enforce it.
- **Grant-authorized messages are refused.** A message authorized by grants is refused as a tool. Tools
  authorized by roles or policies through the core authorization middleware are supported.

See `ARCHITECTURE.md` in this package for the guarantees in falsifiable terms and the tests that enforce them.

## License

See the repository licence files.
