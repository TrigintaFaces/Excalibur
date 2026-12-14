# Native typed dispatch probe

Verifies, in a published native executable, that every handler the source generator discovered is
dispatched through its generated typed plan and never through the untyped `IHandlerInvoker`. Messages are
declared in `TypedDispatchAotProbe.Contracts`, a library with no generator; handlers are declared here and
registered with the generated `AddDiscoveredHandlers()`.

```powershell
dotnet publish tests/harnesses/TypedDispatchAotProbe/TypedDispatchAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -o artifacts/typed-dispatch-aot
./artifacts/typed-dispatch-aot/TypedDispatchAotProbe.exe
```

The default run replaces `IHandlerInvoker` with one that throws, so a fallback to the untyped path fails the
probe. `--measure-only` keeps the shipped invoker and prints bytes allocated and mean nanoseconds per typed query dispatch, for
comparison across builds and against a JIT build of the same project (`-p:PublishAot=false`).
Every run emits a flushed `FIRST_DISPATCH` marker immediately after validating the first result and before
the remaining cases or warm-up. It records registration, container build, dispatcher resolution, the
first `DispatchAsync` call, and `Main`-to-result milliseconds separately. Query/context allocation is
outside the dispatch-call timer. Compiler, trimming and AOT warnings are errors.

Use `--measure-only --cold-only` with the already built managed or native executable for fresh-process
first-result measurements. This runs the shipped invoker, validates the result, emits the marker, disposes
the provider, and exits; it does not run or claim the full correctness suite. Run the ordinary native trap
probe separately. A parent measuring process launch to receipt of the marker also includes runtime
startup, probe JIT where applicable, formatting, and pipe overhead. It is not dispatch-call latency or a
claim of a cold operating-system/filesystem cache. Keep the probe source identical across comparisons.
