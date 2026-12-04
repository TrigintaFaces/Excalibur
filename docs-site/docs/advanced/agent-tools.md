---
sidebar_position: 9
title: AI Agent Tools
description: Expose dispatch commands and queries to an AI agent as tools, with identity, strict arguments and Native AOT
---

# AI Agent Tools

`Excalibur.Dispatch.AgentTools` hands your commands and queries to an AI agent as `Microsoft.Extensions.AI`
functions. A tool call is an ordinary dispatch: it goes through your pipeline, so the authorization, tenancy,
validation and audit you already have apply to it. The package runs trimmed and Native AOT.

```bash
dotnet add package Excalibur.Dispatch.AgentTools
```

## Ten minutes to a working tool

**1. Mark a message as a tool.** A message is never a tool unless you say so. The name is what a model calls, so
you state it; it is not taken from the type name.

<!-- snippet: message -->
```csharp
/// <summary>Moves money.</summary>
/// <param name="FromAccount">The account to take the money from.</param>
/// <param name="ToAccount">The account to pay the money into.</param>
/// <param name="Amount">How much to move.</param>
[AgentTool("transfer_funds", Description = "Moves money between two of the caller's accounts.")]
public sealed record TransferFunds(string FromAccount, string ToAccount, decimal Amount) : IDispatchAction<TransferReceipt>;

public sealed record TransferReceipt(string ConfirmationNumber, decimal Amount);

// The context declares no options: the tools package sets the strictness tools need.
[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
internal sealed partial class AppJson : JsonSerializerContext;
```

Your handler does not change. Argument descriptions come from `[Description]`, or from the `<param>` and
`<summary>` documentation you already write (set `GenerateDocumentationFile` so the compiler reads it).

**2. Register the tools.**

<!-- snippet: registration -->
```csharp
services.AddDispatch(dispatch =>
{
	dispatch.AddHandlersFromAssembly(typeof(TransferFunds).Assembly);
	dispatch.AddAgentTools(tools =>
	{
		tools.AddDiscoveredTools();                     // generated: one call per [AgentTool] in this project
		tools.UseJsonTypeInfoResolver(AppJson.Default); // your source-generated JSON context
		tools.UseCallerResolver<SignedInUserResolver>(); // where the caller comes from: required
	});
});
```

`AddDiscoveredTools()` is generated into each project that declares tools, as an `internal` method, the same way
handler discovery is. A library that declares tools exposes its own registration method for the application to
call.

**3. Hand the tools to a chat client.** With plain `IChatClient` and the first-party function-invoking client:

<!-- snippet: chatclient -->
```csharp
var catalog = provider.GetRequiredService<AgentToolCatalog>();
var options = new ChatOptions { Tools = [.. catalog.Tools] };

using var client = new FunctionInvokingChatClient(chatClient);
var response = await client.GetResponseAsync("Move 25 from CHK-1 to SAV-1.", options);
```

Read the catalog once and keep it. The same tool instances serve every user: nothing about a caller is stored in
a tool. To give an agent only some tools, filter `catalog.Tools`.

With Microsoft Agent Framework the tools are passed the same way. This line uses the `Microsoft.Agents.AI`
package; check it against the version you install.

<!-- not-compiled -->
```csharp
AIAgent agent = chatClient.AsAIAgent(instructions: "You are a banking assistant.", tools: [.. catalog.Tools]);
```

## Who the call runs for

Every tool call needs a caller: the party whose rights it runs with. There is no default and no anonymous
switch. You state where the caller comes from, and it is asked again **for every call**, in a service scope the
package creates for that call.

<!-- snippet: resolver -->
```csharp
public sealed class SignedInUserResolver(CurrentJob job) : IAgentToolCallerResolver
{
	public ValueTask<AgentToolCaller?> ResolveAsync(AgentToolInvocationContext invocation, CancellationToken cancellationToken) =>
		ValueTask.FromResult(job.Owner is null ? null : new AgentToolCaller(job.Owner, job.TenantId));
}
```

Returning `null`, throwing, or taking longer than `AgentToolsOptions.CallerResolutionTimeout` ends the call as
`unauthenticated`, and nothing is dispatched.

:::warning Read the caller from the call in progress
A host attaches a service provider to a tool call when the **agent is built**. An agent built during one user's
request and used again for another still carries the first request's provider. The package never runs your
message in that provider, and your resolver should not read identity from
`AgentToolInvocationContext.HostServices`.
:::

### In a web application

Add `Excalibur.Dispatch.AgentTools.AspNetCore`:

<!-- snippet: caller-web -->
```csharp
services.AddHttpContextAccessor();
services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
{
	tools.AddDiscoveredTools();
	tools.UseJsonTypeInfoResolver(AppJson.Default);
	tools.UseHttpContextCaller(); // the user of the HTTP request that is invoking the tool
}));
```

### In a worker or a function

<!-- snippet: caller-worker -->
```csharp
services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
{
	tools.AddDiscoveredTools();
	tools.UseJsonTypeInfoResolver(AppJson.Default);
	tools.UseCallerResolver(static (services, invocation, cancellationToken) =>
	{
		// The scope is created for this invocation, so a scoped service here belongs to this call.
		var job = services.GetRequiredService<CurrentJob>();
		return ValueTask.FromResult<AgentToolCaller?>(
			job.Owner is null ? null : new AgentToolCaller(job.Owner, job.TenantId));
	});
}));
```

### In a test

The claims types below come from `System.Security.Claims`.

<!-- snippet: caller-test -->
```csharp
var alice = new ClaimsPrincipal(new ClaimsIdentity(
	[new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "teller")],
	authenticationType: "test"));

services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
{
	tools.AddDiscoveredTools();
	tools.UseJsonTypeInfoResolver(AppJson.Default);
	tools.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(alice)));
}));
```

Inside a handler, `context.GetCaller()` returns the caller of the call. A message your handler dispatches in turn
carries the same caller.

### Tenant

`AgentToolCaller.TenantId` is the tenant of the call. A value with leading or trailing whitespace is refused as
`invalid_tenant`; it is never trimmed. With the tenant middleware in the pipeline, the caller's tenant wins, and a
tenant asserted another way that disagrees with it is refused.

## What the model receives

### The schema

This is the schema the model is shown for `transfer_funds` above, printed from a run:

<!-- schema: transfer_funds -->
```json
{"type":"object","properties":{"fromAccount":{"type":"string","description":"The account to take the money from."},"toAccount":{"type":"string","description":"The account to pay the money into."},"amount":{"type":"number","description":"How much to move."}},"required":["fromAccount","toAccount","amount"],"additionalProperties":false}
```

The schema and the code that reads the model's arguments come from one strict contract, so they cannot disagree.
The package sets the rules; your JSON context only supplies the types:

- names are camelCase;
- every constructor parameter and every `required` member must be present;
- an argument the message does not have is refused;
- `null` is refused where the member is not nullable;
- an enum is exchanged by member name, exactly as written in code;
- an integer must be written as an integer (`1`, not `1.0`) and within the member's range.

A model that leaves out `amount` does not transfer zero. It gets this, and nothing is dispatched:

```json
{"status":"refused","error":{"code":"invalid_arguments","message":"Argument 'amount' is required (number). Supply it and call again."},"retry":"after_fixing_arguments","reference":"2bf70e30-be31-48e9-88cf-4888ea00d538"}
```

### The envelope

Every call returns one shape. `retry` is `never`, `later` or `after_fixing_arguments`. `reference` is the
correlation id of the call: look it up in your logs.

| `status` | `error.code` | Meaning | What a model should do |
|---|---|---|---|
| `completed` | | The handler ran. `result` holds its value | Use the result. Never call again for the same request |
| `completed` | | The handler ran. `resultOmitted` is `result_too_large` or `result_unavailable` | Treat it as done. Never call again |
| `accepted` | | The request is running in the background | Say it is in progress. Do not call again |
| `duplicate`, `in_flight` | | Your pipeline reported the request as already done, or already running | Do not call again |
| `refused` | `invalid_arguments` | The arguments do not match the schema. `message` names the argument | Fix the argument and call again |
| `refused` | `validation_failed` | Your validation refused the message. `error.members` lists each one | Fix them and call again |
| `refused` | `unauthenticated` | No caller was established, or the caller is not signed in | Stop. Ask the user to sign in |
| `refused` | `forbidden` | The caller is not permitted | Stop. Do not call again |
| `refused` | `invalid_tenant` | The tenant is malformed, or required and absent | Stop |
| `refused` | `grant_authorization_unsupported` | The message is authorized by grants, which tools do not support yet | Stop |
| `failed` | your problem type | Your handler declared a failure. `message` is your own detail | Follow `retry` |

`refused` means nothing ran. `failed` means your handler said no in its own words; **that text is shown to the
model and so to your user**.

An unexpected exception is not an envelope. The tool throws an exception that carries none of the original text,
the host tells the model the call failed, and the original is in your log under the same reference.

### After the handler ran, the answer is always `completed`

Once your handler has succeeded, the tool never reports anything but `completed`. A result that is larger than
`AgentToolsOptions.MaxResultBytes` (1 MiB by default, a safety bound and not a tuning value) is omitted, never
truncated. A model told "refused" would run a transfer that already happened.

## Authorization

Tools are authorized by the pipeline. Add the core authorization middleware and your `IAuthorizationService`
decides, about the caller of the call:

```csharp
dispatch.UseAuthorization();
```

What can be decided from the tool and the caller alone is decided **before the model's arguments are read**: the
caller resolves; where authorization applies to the message, the caller is signed in; the tenant is well formed;
the message is not a grant-authorized one. A call refused there never reaches the argument reader.

That early step is not the authorization decision. A rule that depends on what the message contains, and any rule
your `IAuthorizationService` evaluates (a required role, for example), is evaluated by the pipeline after the
arguments are read. The early step can only refuse sooner. It never allows what the pipeline would refuse.

:::caution Grant-authorized messages cannot be tools yet
A message authorized by grants (for example one that carries a permission attribute from the grants-based
authorization package) is refused as a tool with `grant_authorization_unsupported`. Authorize tool messages with
roles or policies through the core authorization middleware.
:::

## Approval is a marker

```csharp
[AgentTool("close_account", Description = "Closes an account for good.", RequiresApproval = true)]
```

The tool is handed out as an approval-required function. A host that implements the first-party approval flow,
such as the function-invoking chat client and Microsoft Agent Framework, asks before calling it. **This is a
marker, not enforcement.** The tool cannot tell whether approval happened. A host that ignores the marker runs
the tool.

## A tool call is not deduplicated

A tool call is not deduplicated by this package. A model can repeat itself, a host can resume a session and
replay a turn, and a retry can deliver the same call twice. Each one is another dispatch. A handler whose effect
must not repeat needs its own idempotency: put an operation id in the message and have the handler check it.

## A message you cannot attribute

<!-- snippet: explicit -->
```csharp
tools.AddTool<GetBalance, Balance>(options =>
{
	options.Name = "read_balance";
	options.Description = "Reads the balance of one account.";
	options.MemberDescriptions["Account"] = "The account to look up.";
	options.UseEnum<AccountKind>(); // every enum the message or its result uses
});
```

## Cost

The schema of a tool is built at run time, once, the first time it is read. Measured in a Native AOT executable
on a developer machine: 0.34 ms for the first schema, 0.10 ms for a second tool with an enum and a nested list,
and 1.6 ms to build and validate a catalog of three tools at start-up. Under the just-in-time runtime the first
schema took 9 ms. Reading `catalog.Tools` and each tool's `JsonSchema` at start-up moves the cost out of the
first request.

## Troubleshooting

The application refuses to start, listing every tool that cannot work at once:

| Message starts with | Fix |
|---|---|
| `No caller resolver is registered` | Call `UseCallerResolver` or `UseHttpContextCaller` |
| `Tool 'x': no handler is registered` | Register the handler for the message |
| `Tool 'x': the JSON contract does not describe` | Add `[JsonSerializable(typeof(...))]` for the type to your context |
| `Tool 'x': ... uses the enum` | Call `UseEnum<TEnum>()` on an explicit registration |
| `Tool 'x': the name is used by both` | Give each tool its own name |
| `Tool 'x': no description` | Set `Description`, add `[Description]`, or write a `<summary>` |
| `Tool 'x': ... grant-authorized tools are not supported yet` | Authorize the message with roles or policies |

Build diagnostics:

| Id | Meaning |
|---|---|
| `ATOOL001` | `[AgentTool]` on a type that is not a dispatch action |
| `ATOOL002` | The tool name is not 1 to 64 letters, digits, `_` or `-` |
| `ATOOL003` | Two tools share a name |
| `ATOOL004` | The type is abstract, generic or not reachable from generated code |
| `ATOOL005` | No description: set it on the attribute, add `[Description]`, or write a `<summary>` |
| `ATOOL006` | Warning: an argument has no description |
| `ATOOL010` | A member typed `object` or `dynamic` |
| `ATOOL011` | `[JsonConverter]` on a type or member the tool uses |
| `ATOOL012` | A polymorphic type |
| `ATOOL013` | A dictionary whose keys are not strings |
| `ATOOL014` | A recursive type |
| `ATOOL015` | `[JsonExtensionData]`, which would accept every unknown argument |
| `ATOOL020` | Warning: the type is in no `[JsonSerializable]` in this project |
| `ATOOL021` | The same, as an error, in a trimmed or Native AOT project |

At run time, every outcome other than `completed` is logged once at warning level with the tool name, the status
and code, the call id when the host supplied one, the correlation id, the tenant, the user id and, for
`invalid_arguments`, the argument name. Argument values are never logged.

| The model sees | Look for |
|---|---|
| `unauthenticated` on every call | The resolver returned `null`. In a web application: is `AddHttpContextAccessor()` registered, and is the request authenticated? |
| `forbidden` | Your authorization service refused the caller. The reason is in your log, not in the envelope |
| `invalid_arguments` for a number | The model sent `"1"` or `1.0` where an integer is expected |
| A generic "function failed" | An unexpected exception. Search your log for the reference in the exception message |

## See also

- [Source generators](./source-generators.md)
- [Native AOT](./native-aot.md)
