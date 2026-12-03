# Excalibur.Dispatch.AgentTools.SourceGenerators

Source generator for **Excalibur.Dispatch.AgentTools**. For every message marked `[AgentTool]` it emits one
registration call inside a generated `AddDiscoveredTools()` method, and it reports at build time the tool shapes
that cannot be exposed to a model (diagnostics `ATOOL001` to `ATOOL021`).

It emits registration only. The JSON schema a model is shown and the reader that turns its arguments into a
message are both derived at run time from one JSON contract, so they cannot drift apart.

This project is **not published as its own NuGet package**. It ships as an analyzer asset inside the
`Excalibur.Dispatch.AgentTools` package; consumers get it by referencing that package.
