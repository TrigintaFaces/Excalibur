# Agent Tools

Three dispatch actions handed to an AI agent as tools with `Excalibur.Dispatch.AgentTools`:

| Tool | Message | Shows |
|---|---|---|
| `get_balance` | a query | a result returned to the model, with an enum written by name |
| `transfer_funds` | a command | strict arguments, the caller reaching the handler, and the handler's own operation id |
| `close_account` | a command marked `RequiresApproval` | the host asking before it calls the tool |

## Run it

```bash
dotnet run
```

By default the "model" is a scripted chat client in `Program.cs`. **No model and no network are used.** The
script makes the calls a real model might, including two it should not:

1. `transfer_funds` with the amount missing. The tool refuses with `invalid_arguments` and names the argument;
   nothing is dispatched.
2. `transfer_funds` again, complete. The transfer is applied.
3. `transfer_funds` a third time with the same arguments. The tool dispatches it again, because this package does
   not deduplicate tool calls. The handler checks its own `OperationId` and does not move the money twice.
4. `get_balance`.
5. `close_account`. The function-invoking client stops and returns an approval request instead of calling the
   tool. The sample approves it, and only then does the handler run.

## Use a real chat client

One switch selects a real model instead of the script:

```bash
AGENT_TOOLS_SAMPLE_CHAT_CLIENT=OpenAI OPENAI_API_KEY=... dotnet run
```

`OPENAI_MODEL` optionally names the model. This mode sends the tool schemas and the conversation to the provider
and is the way to see whether a provider accepts the exported schemas. The provider package is referenced by this
sample only; no framework package references a model provider.

## What to look at

- `TransferFunds`, `GetBalance`, `CloseAccount`: ordinary dispatch actions with `[AgentTool]` and `[Description]`.
- `BankJson`: a source-generated JSON context with **no options**. The tools package sets the strictness.
- `AddAgentTools(...)` in `Program.cs`: the generated `AddDiscoveredTools()`, the JSON context, and the caller.
- `Ledger.TryTransfer`: the handler's own idempotency.

A web application calls `tools.UseHttpContextCaller()` from `Excalibur.Dispatch.AgentTools.AspNetCore` in place
of the delegate this console sample uses.
