# Direct cache invalidation NativeAOT probe

This probe resolves the registered `ICacheInvalidationService` and verifies ordinary-tag
stamp propagation to a second provider after its memo refreshes. It also checks unrelated
stamp preservation and native string-cache invalidation. The backend is shared in-memory
storage; no Redis server or application database is used.

`CachingRoundTripArm.cs` drives the caching middleware that `AddDispatchCaching()` registers: a
first host stores an `ICacheable<T>` result in a distributed cache it shares with a second host,
the second host is served the typed result without running the handler, and a result whose type
the application's `JsonSerializerContext` does not describe is served by the handler every time
instead of being cached.

```powershell
dotnet publish tests/harnesses/CacheInvalidationAotProbe/CacheInvalidationAotProbe.csproj -c Release -r win-x64 -m:1 -nodeReuse:false -p:UseSharedCompilation=false -p:BuildExamplesAndTests=true
```

Follow repository build-slot and bounded-process requirements when running this command.
Execute the published executable to verify behavior; publishing alone is not a pass.
The executable asserts that dynamic code is disabled. It does NOT detect native execution:
`RuntimeFeature.IsDynamicCodeSupported` is a feature switch that `PublishAot` writes into
`runtimeconfig.json`, so it reads the same under a managed `dotnet run`. Only running the published
native executable establishes native behavior.

Use `-p:` rather than `/p:`: under a POSIX shell the leading slash is rewritten and MSBuild reads the
argument as a second project (`MSB1008`). On Windows the native link locates the MSVC toolchain
through `vswhere.exe`; if the Visual Studio Installer directory is not on `PATH` the link fails with
exit code 123 naming `vswhere.exe` rather than the missing `PATH` entry.

The probe carries no trimming or AOT suppression; `AddDispatchCaching()` no longer carries a
trimming or dynamic-code requirement.

**The warnings-as-errors publish still fails, and not because of this repository's code.**
Measured 2026-11-25 with Microsoft.Extensions.Caching.Hybrid 10.5.0: every remaining IL warning
(three each of IL2026, IL3050 and IL2070) is in that package's own `DefaultJsonSerializerFactory`,
which `AddHybridCache()` registers unconditionally (upstream: dotnet/extensions issue 5624). No
`Excalibur.*` assembly produces one. To measure behaviour natively while that stands, publish with
the warnings reported rather than fatal and count them by origin:

```powershell
dotnet publish tests/harnesses/CacheInvalidationAotProbe/CacheInvalidationAotProbe.csproj -c Release -r win-x64 -nodeReuse:false -p:BuildExamplesAndTests=true -p:TreatWarningsAsErrors=false -p:ILLinkTreatWarningsAsErrors=false -o artifacts/cache-invalidation-aot
./artifacts/cache-invalidation-aot/CacheInvalidationAotProbe.exe
```

Bead `Excalibur_Dispatch-kpc7hg` tracks the upstream warnings. The managed caching suite is
separate evidence.
