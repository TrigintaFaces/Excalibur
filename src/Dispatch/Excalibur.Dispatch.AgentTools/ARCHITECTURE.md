# Excalibur.Dispatch.AgentTools: guarantees

This package is an inbound door to the dispatch pipeline. A model, through a host, asks for a tool call; the
package turns it into one `IDispatcher.DispatchAsync` call and reports what happened. It owns four things: the
opt-in, the argument-to-message mapping, the identity it hands the pipeline, and the mapping of the outcome
back. Authorization, tenancy, validation, audit and retries are the pipeline's and are not reimplemented here.

Test names below are in `tests/unit/Excalibur.Dispatch.AgentTools.Tests` unless another project is named.

## What the seam is held to

| | Property |
|---|---|
| **One contract** | The schema a model is shown and the reader that accepts its arguments describe the same set of documents. |
| **One identity** | A handler effect for a call commits only if authorization was evaluated against the caller of *that* invocation. |
| **No false failure** | The model is never told an operation failed, or was refused, after its effect committed. |
| **Decide before opening** | What can be decided from the tool and the caller alone is decided before the model's arguments are read. |
| **Nothing leaks** | No exception text, type name, namespace or path from the application reaches the model. |

## Guarantees

### G1. A tool call is a dispatch

A tool invocation reaches its handler only through `IDispatcher.DispatchAsync`, through the same stages, in the
same order, as a direct dispatch of the same message.

- How: `Internal/DispatchAgentTool.cs`, `ActionAgentTool<TMessage>.DispatchAsync` and
  `ActionAgentTool<TMessage, TResponse>.DispatchAsync` are the only two call sites, and both call the dispatcher.
- Arm: `PipelineShould.Reach_the_handler_through_the_same_stages_as_a_direct_dispatch`.

### G2. Schema and reader are one contract

Both are derived from a single `JsonSerializerOptions` instance that the package builds over the application's
type metadata (`Internal/AgentToolJson.cs`, `CreateOptions`). The package sets the behaviour: camelCase names,
unknown members refused, required constructor parameters and `required` members enforced, `null` refused where
the member is not nullable, duplicate members refused, enums exchanged by exact member name. The application's
own JSON context is not changed and its declared options do not apply to tool calls.

The generator emits no schema and no reader.

- Arms: `StrictArgumentsShould` (seven arms; the smallest example with `amount` missing is refused and nothing is
  dispatched); `SchemaReaderAgreementProperties.Accept_exactly_the_documents_the_exported_schema_allows` in
  `tests/property/Excalibur.Dispatch.AgentTools.Properties`, which puts generated documents to both the schema and
  the reader for seven message shapes and requires the same answer.
- The property arm reddens when any of these is removed: required constructor parameters, nullable annotations,
  the integer range in the schema, the element schema of a collection of enums, exact enum casing.
- Limits of the property arm: the message shapes are a fixed family, because each needs source-generated metadata;
  the documents are generated. Two leaves are excluded from one direction, and both are a loud refusal, never a
  wrong value: an integer written with a fraction or exponent (`1.0`), which JSON Schema calls an integer and the
  reader refuses; and a string at a `format` leaf (`uuid`, `date-time`, `date`), which a schema validator does not
  check.

### G3. One invocation, one identity, one scope

For every invocation the package creates its own service scope, resolves the caller through
`IAgentToolCallerResolver` inside that scope, and states it on the message context as the caller of that
invocation. It never passes the provider a host attached to the call to the pipeline: a host attaches that
provider when the agent is built, so it can belong to another caller's request.

- A resolver that returns `null`, throws, or exceeds `AgentToolsOptions.CallerResolutionTimeout` ends the call as
  `unauthenticated`. Nothing is dispatched.
- A tenant is validated by constructing `TenantId`, which refuses padding. It is never trimmed.
- There is no default resolver and no anonymous switch.
- Arms: `IdentityShould` (twelve arms), including
  `Serve_two_callers_concurrently_from_one_catalog_each_as_themselves` and
  `Run_every_invocation_in_its_own_scope_and_never_in_the_scope_the_host_attached`.

### G4. The caller cannot be transplanted, and it follows the work

The caller is carried in a context feature that is bound to the context it was stated on. A reader on any other
context sees no caller, so copying a context's feature entries elsewhere does not carry the caller with them.

| Carrier | Behaviour |
|---|---|
| A child context, and a dispatch with no context made inside a handler | Carries the caller, as a new instance bound to the new context |
| A background snapshot | Carries the caller, with the principal copied so the snapshot owns it |
| A batch context | Does not carry it: a batch has no single caller |
| Serialization, stores, inbound metadata | Never: it is not written and cannot be rebuilt from metadata |

- The core authorization stage authorizes the stated caller. If an authentication stage also produced an
  authenticated principal that does not name the same subject, the message is refused. A stated caller that is
  not authenticated is treated as no principal: a denial unless anonymous access is allowed.
- The tenant stage takes the stated caller's tenant, refuses an asserted tenant that disagrees with it, and binds
  its tenant-claim check to the stated caller's principal.
- The authentication and authorization stages read the caller; they never write it. There is no public way to
  state a caller.
- Arms: `MessageCallerFeatureShould` (nineteen arms) in `tests/unit/Excalibur.Dispatch.Messaging.Tests`;
  `IdentityShould.Carry_the_caller_to_a_follow_up_dispatch_made_three_ways`;
  `IdentityShould.Not_let_a_caller_be_transplanted_by_copying_feature_entries`.
- Limit: this holds against ordinary in-process code. Code that uses reflection or unsafe accessors inside the
  process can defeat it. That is the in-process trust line.

### G5. Decide before opening

Before the argument reader is invoked, in this order: the caller resolves; where the core authorization stage
applies to the message type and does not allow anonymous access, the caller is authenticated; the tenant is well
formed; the message type is not one an authorization package reports as authorized by grants. A call refused at
any of these steps never reaches the reader.

- How: `Internal/DispatchAgentTool.cs`, `InvokeCoreAsync`. The authenticated-caller question is answered by the
  authorization stage's own type-level rule (`AuthorizationMiddleware.DeniesUnauthenticatedCaller`), so the early
  answer and the answer on the path come from one function.
- Arms: `DecideBeforeParsingShould` (seven arms): refused with no caller, refused as not authenticated, refused for
  a malformed tenant and refused as grant-authorized all leave the reader's invocation count at zero; an admitted
  call makes it one.
- **Limit, exactly:** a requirement that depends on the message's content (a condition over a field, a check
  against a particular resource) cannot be decided before the arguments are read. A requirement evaluated by the
  application's authorization service, such as a required role, is evaluated by the pipeline, after the arguments
  are read: the core package has no declaration of a role or policy on a message type that could be evaluated
  earlier. The pipeline's authorization remains the authority for every call. The early step can only refuse
  earlier; it never allows what the pipeline would refuse, and the pipeline is never skipped because the early
  step passed (`DecideBeforeParsingShould.Leave_the_pipeline_as_the_authority_for_a_call_it_lets_through`).

### G6. After success, only `completed`

Once the dispatch has returned success the tool reports `completed` and nothing else. It does not throw and does
not refuse after that point. A result that cannot be serialized, a result larger than
`AgentToolsOptions.MaxResultBytes`, and a cancellation that arrives after the handler returned are all reported
as `completed`, with `resultOmitted` saying why the result is not shown. A result is never truncated.

- Arms: `PipelineShould.Report_completed_with_the_result_omitted_when_the_result_is_too_large`,
  `..._when_the_result_cannot_be_serialized`, `Report_completed_when_the_host_cancels_after_the_handler_returned`.

### G7. Expected outcomes are returned; unexpected ones leak nothing

An expected failure returns the envelope with a stable `code`, a `message` written for a model, a `retry` hint
(`never`, `later`, `after_fixing_arguments`) and a `reference` (the correlation id). The text of an argument
refusal is the package's own (the argument's JSON name and the JSON type the schema expects); the serializer's
text is never shown.

An unexpected failure before the effect throws an `InvalidOperationException` with no inner exception and none of
the original text. The original is logged with the same reference.

| Disposition or failure | Envelope |
|---|---|
| Handled, served from cache | `completed` |
| Accepted for background execution | `accepted` |
| Suppressed as a duplicate, in flight elsewhere (reported by the application's own pipeline) | `duplicate`, `in_flight` |
| Arguments refused by the contract | `refused` / `invalid_arguments` |
| No caller, or caller not authenticated where required | `refused` / `unauthenticated` |
| Authorization refused (a thrown `UnauthorizedAccessException`, or a failed result with status 403) | `refused` / `forbidden` |
| Tenant not well formed, or required and absent | `refused` / `invalid_tenant` |
| Validation failed | `refused` / `validation_failed`, one entry per member |
| Message authorized by grants | `refused` / `grant_authorization_unsupported` |
| A failed result that carries problem details below status 500 | `failed`, with the application's own code and detail |
| Anything else | a sanitized exception |

- Arms: `PipelineShould` (nineteen arms); `FunctionInvocationShould` (eleven arms) drives the same outcomes through
  the first-party function-invoking chat client with a scripted chat client, including
  `Never_show_the_model_an_unexpected_exceptions_text` with detailed errors off and on.

### G8. Cancellation

Cancelling the host's token cancels the dispatch, and `OperationCanceledException` propagates. It is never mapped
to an envelope.

- Arm: `PipelineShould.Cancel_the_dispatch_and_propagate_cancellation_when_the_host_cancels`.

### G9. Start-up refuses what cannot work

Every problem of every tool is reported together, by tool name, when the options are validated: no caller
resolver; no handler for a message; no JSON metadata for a message or result type; an enum that was not declared
for tools; a duplicate, missing or invalid name; a missing description; a member typed `object`; a polymorphic
type; an extension-data member; a custom converter on a member; a dictionary with non-string keys; a recursive
type; a message an authorization package reports as authorized by grants.

- How: `Internal/AgentToolsValidator.cs`, registered with `ValidateOnStart()`. A host that does not run start-up
  validation gets the same refusal the first time the catalog is resolved.
- Arm: `PipelineShould.Refuse_to_start_and_name_every_tool_with_a_problem_together`.

### G10. A guard on the path

A middleware seated at the end of the pipeline, immediately before the handler, refuses a tool message when the
context carries no caller of its own, when an authorization package reports the message type as authorized by
grants, or when an authorization decision was recorded on the context by something other than the core
authorization stage (which records none). It acts only on a context the tool entry point marked.

- How: `Internal/AgentToolGuardMiddleware.cs`.
- Arm: `PipelineShould.Refuse_on_the_path_when_an_authorization_decision_was_recorded_by_another_authorizer`, which
  also asserts that an ordinary call still completes.
- The guard's other two conditions repeat refusals G5 already makes before the arguments are read (no caller, a
  message an inspector reports). They are a second line behind G5 and have no arm of their own: removing one of
  them changes nothing an arm can observe while G5 holds. They are **UNVERIFIED** in isolation.

### G11. No run-time reflection

A Native AOT publish of `tests/harnesses/AgentToolsAotProbe` produces no trim or AOT diagnostic on a framework
type, and the published executable passes seventeen checks, including every strict refusal of G2, over a JSON
context that declares no options. A clean publish is not the evidence; the run is. The harness is run by hand.

The package reads two attributes at run time and nothing else: `[Description]` on a member, through the
attribute provider the JSON metadata supplies, and `[AllowAnonymous]` on a message type, through the
authorization stage's own cached check.

## Evidence

Every row was checked by planting the change in the last column, watching the named arm fail, and restoring the
file. A guarantee with no row here is not verified by a failing arm.

| Guarantee | Arm | Change that makes it fail |
|---|---|---|
| G1 | `PipelineShould.Reach_the_handler_through_the_same_stages_as_a_direct_dispatch` | Call the handler from the service provider instead of dispatching |
| G2 | `StrictArgumentsShould` (6 of 7 arms) | Build the contract with none of the package's settings |
| G2 | `SchemaReaderAgreementProperties.Accept_exactly_the_documents_the_exported_schema_allows` | Remove required constructor parameters; remove nullable annotations; remove the integer range; remove the enum element schema; read enums ignoring case |
| G3 | `IdentityShould.Run_every_invocation_in_its_own_scope_and_never_in_the_scope_the_host_attached` | Run the message in the provider the host attached |
| G3 | `IdentityShould`, `PipelineShould.Run_the_handler_when_core_authorization_allows_the_caller` | Do not state the caller on the context |
| G3 | `IdentityShould.Refuse_a_padded_or_empty_tenant_without_trimming_it` | Trim the tenant instead of validating it |
| G4 | `MessageCallerFeatureShould` | Drop the owner check; do not carry to a child; let a batch copy it; authorize the items-bag principal; ignore a subject disagreement; ignore the caller's tenant; check the tenant claim of the items-bag principal; let a later principal re-bind the tenant |
| G5 | `DecideBeforeParsingShould` | Read the arguments first; drop the authenticated-caller check; drop the grant check |
| G6 | `PipelineShould.Report_completed_with_the_result_omitted_when_the_result_cannot_be_serialized` | Throw when the result cannot be serialized |
| G7 | `PipelineShould.Throw_a_sanitized_exception_when_the_handler_throws_unexpectedly`, `FunctionInvocationShould.Never_show_the_model_an_unexpected_exceptions_text` | Append the original exception's message |
| G7 | `StrictArgumentsShould.Never_show_the_model_a_type_name_a_namespace_or_a_path` | Return the serializer's own text |
| G7 | `PipelineShould.Never_report_a_disposition_other_than_handled_as_completed` | Stop mapping the duplicate disposition |
| G8 | `PipelineShould.Cancel_the_dispatch_and_propagate_cancellation_when_the_host_cancels`, `FunctionInvocationShould.Stop_when_the_host_cancels_during_a_tool_call` | Dispatch without the host's token |
| G9 | `PipelineShould.Refuse_to_start_and_name_every_tool_with_a_problem_together` | Report success whatever was found |
| G10 | `PipelineShould.Refuse_on_the_path_when_an_authorization_decision_was_recorded_by_another_authorizer` | Drop that condition from the guard |
| G11 | `tests/harnesses/AgentToolsAotProbe`, published and run | Run by hand; not wired to a workflow |
| Approval marker | `FunctionInvocationShould` approval arms, `PipelineShould.Hand_out_an_approval_marked_tool_wrapped_as_approval_required` | Hand the tool out unwrapped |

Not verified by a failing arm: the background-snapshot carrier (it has an arm, and no change was planted against
it); the two guard conditions that repeat G5; the timeout of the caller resolver (it has an arm, and no change
was planted against it).

## Approval is a marker

`RequiresApproval = true` hands the tool out wrapped as the first-party approval-required function. A host that
implements the first-party approval flow asks before calling it. The tool itself receives no evidence that
approval happened and cannot enforce it: a host that ignores the marker runs the tool.

- Arms: `FunctionInvocationShould.Not_run_an_approval_marked_tool_before_it_is_approved`,
  `Run_an_approval_marked_tool_once_after_approval_and_never_after_rejection`.

## Consumer obligations

- **State where the caller comes from**, from state that belongs to the invocation in progress. A resolver that
  reads state captured when the agent was built authorizes every later caller as the first one.
- **Make a handler whose effect must not repeat idempotent.** This package does not deduplicate tool calls. A
  model that repeats a call, a host that resumes a session and a retry each produce another dispatch. Put an
  operation id in the message and check it in the handler.
- **Register an authorization stage** if tools must be authorized. Without one the caller is established and
  carried, and nothing decides what it may do.
- **Treat a declared failure's text as shown to the end user.** The `message` of a `failed` envelope is the
  detail of your own problem details.
- **Declare enums on explicit registrations** with `UseEnum<TEnum>()`. The generated registration does it for
  attributed messages.

## Known gaps

- **Grant-authorized messages cannot be tools.** Grant evaluation takes the user from an ambient authentication
  token, not from the caller of the invocation, so a grant decision for a tool call would be made about a
  different party. Such a message is refused at start-up by tool name once the authorization package registers
  an `IGrantRequirementInspector`, and on the path in every case (G10). No authorization package registers an
  inspector yet, so today the start-up refusal does not fire for such a message and the refusal is made on the
  path, after the grant stage ran.
- **No required role or policy is decided before the arguments are read.** See G5.
- **An authorization stage that reads an ambient identity** other than the stated caller (for example one that
  reads the current HTTP user) decides about that identity. With `UseHttpContextCaller()` the two are the same
  party. With another resolver they may not be.
- **No model of the identity property.** The identity guarantees are covered by example arms and one concurrency
  arm, not by a checked model.
- **Provider acceptance of the exported schema is not verified.** The schema is plain JSON Schema with no
  references. Whether a given model provider accepts every keyword in it is exercised only by the sample's
  real-chat-client mode.
- **The guard runs only where it is seated.** A pipeline profile that omits it handles the tool message without
  the guard's check; this is logged as a warning for each such call and is not refused, because the effect has
  already committed when it can be observed.
- **The call id is recorded, not used.** A host or a test may supply one under
  `AgentToolInvocationContext.CallIdContextKey`; it appears in diagnostics only.
