# Serverless hosting: the invocation context

This package and its three hosts (`Excalibur.Dispatch.Hosting.AwsLambda`,
`Excalibur.Dispatch.Hosting.AzureFunctions`, `Excalibur.Dispatch.Hosting.GoogleCloudFunctions`) give a
handler one `IServerlessContext` per invocation and run the handler under a token that is cancelled before
the platform kills the invocation.

## Guarantees and Evidence

| # | Guarantee | Seam | RED-detecting arm |
|---|---|---|---|
| 1 | `RequestId` identifies one invocation: two invocations of the same function report different values, and every read within one invocation reports the same value. | Azure: `FunctionContext.InvocationId`, captured in the `AzureFunctionsServerlessContext` constructor (the function id names the function and is shared by every invocation). Google: the HTTP request's `TraceIdentifier`, or a new identifier when the platform context is not an HTTP request, captured in the `GoogleCloudFunctionsServerlessContext` constructor (an environment variable is process-wide). Lambda: `ILambdaContext.AwsRequestId`. | `AzureFunctionsServerlessContextShould.RequestId_IsTheInvocationId_DistinctPerInvocationAndStableAcrossReads`; `GoogleCloudFunctionsServerlessContextShould.RequestId_IsTheRequestsOwnIdentifier_NotAProcessWideVariable` and `…RequestId_IsStableAcrossReads_AndDistinctPerInvocation_WithoutAnHttpRequest`. |
| 2 | `ExecutionDeadline` is fixed for the invocation, so `RemainingTime` (`ServerlessContextBase`, deadline minus now) decreases as the invocation runs and reaches zero at the deadline. | Both deadlines are computed once, in the constructor. Azure's timeout source, in order: the `AzureFunctionsJobHost__functionTimeout` app setting, then `functionTimeout` in `host.json` next to the app, then the plan default (5 minutes on the Consumption plan, `WEBSITE_SKU=Dynamic`; 30 minutes on every other plan). `-1` is unbounded. Google: `FUNCTION_TIMEOUT_SEC`, else 60 seconds. Lambda: `ILambdaContext.RemainingTime`, which the platform decreases. | `…ServerlessContextShould.RemainingTime_Decreases_BecauseTheDeadlineIsCapturedOnce` (both hosts); `AzureFunctionsServerlessContextShould.ExecutionDeadline_HonoursTheConfiguredFunctionTimeout`, `…DefaultsToThirtyMinutes_OnEveryPlanButConsumption`, `…IsUnbounded_WhenTheFunctionTimeoutIsMinusOne`, `…ReadTheFunctionTimeoutFromHostJson`. |
| 3 | The handler's token is cancelled at the remaining time less a 500 ms cleanup reserve, or at `ServerlessHostOptions.ExecutionTimeout` if that is shorter, and immediately when the remaining time is already inside the reserve. An unbounded budget schedules no cancellation. | `ServerlessHostOptions.ComputeExecutionTimeout`, called by every host's `ExecuteAsync`. | `ServerlessCleanupReserveParityShould`; the host provider suites' `…WhenRemainingTimeBelowCleanupReserve_CancelsImmediatelyAndMapsToTimeout`. |
| 4 | A host leaves `IServerlessContext.Properties` exactly as the caller filled it. | No host writes to the bag. | `ServerlessPropertiesUntouchedShould.Leave_the_callers_properties_as_the_caller_set_them` (all three hosts). |

## Tenant and correlation

**The hosts read no trigger headers, and so they set no tenant or correlation id.** `ExecuteAsync` receives
the trigger's payload as an opaque input, not its headers. The tenant of a dispatched message is decided
where the message is read:

- For a message trigger, by the inbound dispatcher's tenancy mode (`TransportConsumerOptions.Tenancy`):
  the endpoint's tenant, or the tenant the message names.
- For an HTTP trigger, by the caller: resolve it from the request (`HttpContext.TenantId()` in
  `Excalibur.Dispatch.Hosting.AspNetCore` reads the `X-Tenant-ID` header, route, query and claims) and set
  it on the message context before dispatching.

## Message triggers

A function that receives a batch from SQS or Service Bus hands it to the endpoint's
`ITransportInboundDispatcher` (registered with `AddTransportInboundDispatcher`, guarantees in the transport
abstractions' architecture document) through the host's adapter:

| Host | Adapter | Settlement |
|---|---|---|
| AWS Lambda, SQS trigger | `SqsInboundDispatcherExtensions.DispatchAsync(sqsEvent, ct)` | Every message not acknowledged is listed in the returned `SQSBatchResponse.BatchItemFailures`, so Lambda deletes only acknowledged messages. A message to dead-letter is listed too and reaches the dead-letter queue through the queue's redrive policy. The event source mapping must report batch item failures. |
| Azure Functions, Service Bus trigger | `ServiceBusInboundDispatcherExtensions.DispatchAsync(messages, messageActions, ct)` | Complete, abandon, or dead-letter per message. The trigger must set `AutoCompleteMessages = false`. |

Evidence: `TriggerInboundDispatchShould` resolves the dispatcher from a real container and runs real
handlers; mutants that drop the SQS group id or the Service Bus dead-letter each turn one arm RED. Neither
adapter is verified against the real platform (UNVERIFIED: no Lambda or Functions runtime here).

## Consumer obligations

- Read `RemainingTime` or the handler's token to bound long work; both decrease.
- Key idempotency or correlation on `RequestId` only within one platform: the three hosts draw it from
  different sources.

## Known gaps

- **Google Cloud functions that do not set `FUNCTION_TIMEOUT_SEC`** (the current generation of Cloud Run
  functions does not) are given a 60-second deadline whatever the configured timeout is. The handler is
  then cancelled early; the cancellation is loud (`TimeoutException`), not silent. UNVERIFIED against a
  deployed function.
- **Azure's `host.json` is read from the application's base directory, once per process.** A
  deployment that places it elsewhere falls back to the app setting and then the plan default.
- The platform values above (Azure plan defaults, the meaning of `-1`) are taken from the platform
  documentation; they are UNVERIFIED against a deployed function app.
