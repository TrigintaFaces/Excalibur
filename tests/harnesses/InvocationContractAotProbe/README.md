# Invocation contract native probe

Publish this executable with Native AOT and run the published binary. A managed run deliberately fails
the first check. This functional probe does not change the separate TypedDispatchAotProbe benchmark inputs.

The main project and its referenced contracts project run the real Dispatch generators. The executable
exercises generated record handlers, inherited interfaces across assemblies, multiple handler contracts,
document Task and action/event ValueTask adapters, and explicit manual Task, Task<R>, ValueTask and
ValueTask<R> registrations. It checks nullable and declared interface responses, capability precedence,
an explicit service-interface bridge for a scoped factory, preserved inherited private context setters
through both activators, hidden read-only property controls, late registered setters, and missing-plan
refusal before handler construction. Explicit composition uses the non-scanning AddDispatch overload.

An additional erased-message check calls the public FinalDispatchHandler with a concrete custom bus.
Its private derived query inherits IDispatchAction<IErasedResult> from the referenced contracts assembly;
there is no handler or invocation plan for that query. An explicit RegisterFactory<IErasedResult> binds
the result contract. The checks require IMessageResult<IErasedResult>, preserve the exact returned
subclass reference, and include a no-response action control. Generated source output is enabled so
the verification receipt can confirm that neither handler-registration initializer names the private
derived query. Result-factory registration alone does not provide its runtime message interface metadata.

No duck-typed handler discovery is claimed. Startup refusal means ordinary framework dispatcher/bus
resolution; constructing a service provider alone is not a universal invocation validation gate.
