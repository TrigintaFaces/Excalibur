---
title: DISP007 — Use the generated handler registration in a trimmed or ahead-of-time project
description: A project that publishes Native AOT or trimmed registers handlers by assembly scanning; switch to the source-generated AddDiscoveredHandlers() registration.
---

# DISP007: Use the Generated Handler Registration in a Trimmed or Ahead-of-Time Project

| Property | Value |
|----------|-------|
| **Diagnostic ID** | DISP007 |
| **Title** | Use the generated handler registration in a trimmed or ahead-of-time project |
| **Category** | Excalibur.Dispatch.Compatibility |
| **Severity** | Warning |
| **Enabled by default** | Yes |
| **Code fix** | Yes |

## Cause

The project sets `PublishAot`, `PublishTrimmed` or `IsAotCompatible` to `true`, and code calls
`AddHandlersFromAssembly(...)` or `AddHandlersFromEntryAssembly()`. Both find handlers with
`Assembly.GetTypes()`. The trimmer cannot see a handler that is reached only that way, so it can remove
it, and the messages it would have handled then fail at run time with `HandlerNotRegisteredException`.

The same calls also raise trim warning `IL2026`, because each overload is annotated
`[RequiresUnreferencedCode]`. DISP007 adds the fix the trim warning cannot offer.

## Examples

### Non-compliant

```csharp
// <PublishAot>true</PublishAot>
// Warning DISP007: 'AddHandlersFromAssembly' finds handlers by reflection, but this project sets PublishAot ...
services.AddDispatch(dispatch => dispatch.AddHandlersFromAssembly(typeof(Program).Assembly));
```

### Compliant

```csharp
services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

`AddDiscoveredHandlers()` is emitted into your project by the source generator bundled in the
`Excalibur.Dispatch` package. It registers, by name, every handler the generator found in the
compilation, so there is nothing for the trimmer to remove. It needs no `using`: it is generated into
the global namespace, so it is in scope wherever the dispatch builder is.

## How to Fix

Apply the code fix, which replaces the call with `AddDiscoveredHandlers()`. The generated method takes
no arguments: it covers the handlers in the project being compiled.

## When to Suppress

Suppress only when handlers live in an assembly the generator does not compile (a third-party or
dynamically loaded plugin) and you have preserved those handler types for the trimmer yourself, for
example with a `TrimmerRootAssembly` item:

```csharp
#pragma warning disable DISP007, IL2026
services.AddDispatch(dispatch => dispatch.AddHandlersFromAssembly(pluginAssembly));
#pragma warning restore DISP007, IL2026
```

### Declaring the obligation instead of suppressing it

The preferred form is not a suppression at all. When the enclosing member declares that it requires
unreferenced code, the obligation passes to its callers and this diagnostic goes silent there, exactly as
the trim warning does:

```csharp
[RequiresUnreferencedCode("The caller preserves the plugin's handler types for the trimmer.")]
public static void AddPluginHandlers(IServiceCollection services, Assembly pluginAssembly) =>
    services.AddDispatch(dispatch => dispatch.AddHandlersFromAssembly(pluginAssembly));
```

The annotation may sit on the member or on its containing type, and it covers a lambda or local function
written inside that member. `[UnconditionalSuppressMessage("Trimming", "IL2026")]` has the same effect.

`[RequiresDynamicCode]` on its own does **not** silence this diagnostic. It declares that the member needs
dynamic code, which is a different hazard; the trimming obligation is still undischarged, and the trim
warning still reports it.

Note that a project-wide suppression of the trim warning — a `NoWarn` entry or
`SuppressTrimAnalysisWarnings` — does not carry over to this diagnostic, which reads the build's
ahead-of-time and trimming properties directly. Suppress this diagnostic by name if that is what you want.

## See also

- [Native AOT](../advanced/native-aot.md)
- [DISP003: Reflection without AOT annotation](./DISP003.md)
