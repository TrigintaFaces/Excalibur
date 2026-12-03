# HelloAot — the smallest Native AOT Dispatch app

One event, one handler, about forty lines, published as a native executable. Start here before the
larger [Excalibur.Dispatch.Aot.Sample](../Excalibur.Dispatch.Aot.Sample/), which is an acceptance harness
for the framework rather than a starter.

## What it shows

| Line | Why it is there |
|------|-----------------|
| `<PublishAot>true</PublishAot>` | publish a native executable with no JIT at startup |
| `dispatch.AddDiscoveredHandlers()` | the source generator registers every handler in the project by name, so the trimmer keeps them; assembly scanning would not (analyzer `DISP007` warns if you use it here) |
| `provider.ValidateStartupGates()` | there is no host, so the framework's fail-fast startup checks run explicitly |

In your own project the only package you need is `Excalibur.Dispatch`; it carries the source generator,
the analyzers and the build properties. This in-repo sample references the source projects instead, so its
project file imports and references them explicitly.

## Run it

```bash
dotnet publish -c Release -r win-x64      # or linux-x64 / osx-arm64: publish on the OS you target
./bin/Release/net10.0/win-x64/publish/HelloAot
```

Expected output:

```text
Order order-1 placed.
Dispatched: True. First dispatch completed 78 ms after process start.
```

## Measured size and cold start

Measured 2026-11-24 on one Windows 11 x64 developer machine, .NET SDK 10.0.404, `win-x64`, Release. The
machine was also running other builds (about 95 `dotnet`/`MSBuild` processes), so treat these as an
upper bound for this machine, not a benchmark. 15 runs each, process started with
`System.Diagnostics.Process`, output redirected.

| Build | Executable | Process start to first dispatch (in-process) | Launch to exit (wall clock) |
|-------|-----------:|---------------------------------------------:|----------------------------:|
| Native AOT (`PublishAot=true`) | 6.7 MB, self-contained | median 78 ms, min 43 ms | median 303 ms, min 183 ms |
| JIT, framework-dependent (`-p:PublishAot=false --self-contained false`) | 4 MB plus the shared runtime | median 437 ms, min 353 ms | median 866 ms, min 457 ms |

"In-process" is `DateTime.Now - Process.GetCurrentProcess().StartTime` printed after the first dispatch
returns. Commands:

```bash
dotnet publish samples/10-aot/HelloAot -c Release -r win-x64 -p:BuildExamplesAndTests=true -o out/aot
dotnet publish samples/10-aot/HelloAot -c Release -r win-x64 --self-contained false -p:PublishAot=false -p:BuildExamplesAndTests=true -o out/jit
```

Not measured here: a Linux build, a cloud function host, or memory use.
