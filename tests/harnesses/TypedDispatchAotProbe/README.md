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
Every run also prints a cold-start line: milliseconds from `Main` to the built container and to the first
completed dispatch. Compiler, trimming and AOT warnings are errors.
