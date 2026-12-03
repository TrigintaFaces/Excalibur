# Excalibur.EventSourcing.Gcs

Google Cloud Storage cold event store for Excalibur event sourcing tiered storage.

## Usage

```csharp
services.AddExcalibur(x => x.AddEventSourcing(es =>
{
    es.UseTieredStorage(options =>
    {
        options.MaxAge = TimeSpan.FromDays(90);
    });
    es.UseGcsColdEventStore(gcs => gcs
        .BucketName("my-cold-events")
        .ProjectId("my-gcp-project"));
}));
```

Implements `IColdEventStore` for archiving old events to Google Cloud Storage with gzip+JSON serialization.

## Native AOT and trimming

This package is **not supported in a Native AOT application** and declares itself so. The Google Cloud
Storage client library builds every request by reflecting over the request object, so a native executable
sends requests with their parameters missing. `UseGcsColdEventStore` carries `[RequiresUnreferencedCode]` and
`[RequiresDynamicCode]`, so the build reports the call, and on a host without dynamic code it throws
`PlatformNotSupportedException` during registration rather than failing on the first storage call. Use
`Excalibur.EventSourcing.AwsS3` or `Excalibur.EventSourcing.AzureBlob` in an application you publish as
Native AOT.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
