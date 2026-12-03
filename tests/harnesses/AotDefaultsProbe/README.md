# Native AOT defaults probe

Verifies, in a published native executable, the behaviour a trimmed consumer gets without opting into
anything beyond the generated handler registration:

- a host that uses no events starts without an event serializer, and resolving one still names the fix;
- an event-sourced host without an event serializer is refused when the host starts;
- the generated `AddDiscoveredHandlers()` registers all four streaming handler interfaces;
- attribute validation refuses a message whose `[Required]` property is read by nothing else, which works only
  because the generated registration roots the public properties of every dispatched message type;
- a message is signed and its signature verified through the registered message serializer, with no
  reflection-based serialization;
- `[PersonalData(MaskInLogs = true)]` values, nested ones included, are masked through source-generated
  metadata (`IDataMasker.MaskObject(obj, typeInfo)`);
- an event notification handler registered with `AddEventNotificationHandler<TEvent, THandler>()` runs, and one
  added to the container directly is refused at start.

```powershell
dotnet publish tests/harnesses/AotDefaultsProbe/AotDefaultsProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -o artifacts/aot-defaults
./artifacts/aot-defaults/AotDefaultsProbe.exe
```

The probe prints one `ok` line per check and `PASS <n> checks`, and exits non-zero on the first failure.
Compiler, trimming and AOT warnings are errors.
