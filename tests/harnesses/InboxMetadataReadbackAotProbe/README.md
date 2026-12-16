# Inbox metadata readback NativeAOT probe

This executable tests the actual SQL Server, Oracle and PostgreSQL inbox metadata readers under NativeAOT. Its project compile-links the production helper files and the existing generated SQL Server/Oracle contexts. It contains no replacement parser and references only Dispatch abstractions for the helpers' existing serialization defaults.

From the repository root:

```powershell
dotnet publish tests/harnesses/InboxMetadataReadbackAotProbe/InboxMetadataReadbackAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UsePackageReferences=false -o artifacts/inbox-metadata-readback-aot
./artifacts/inbox-metadata-readback-aot/InboxMetadataReadbackAotProbe.exe
```

The probe refuses managed execution or reflection-enabled JSON. Warnings and trim/AOT diagnostics are errors. It checks metadata after each reader returns, including strings, Unicode, booleans, explicit nulls, nested objects and arrays, empty containers, large integers, decimal precision, escaped keys, duplicate keys, empty representations, and malformed/non-object rejection. This also detects a PostgreSQL reader returning elements backed by a disposed `JsonDocument`.

This is parser-only native verification. Managed tests against real SQL Server, PostgreSQL and Oracle establish that the provider read mappers use these readers. Passing this probe does not certify Dapper, database drivers, connection handling or the complete providers for NativeAOT.
