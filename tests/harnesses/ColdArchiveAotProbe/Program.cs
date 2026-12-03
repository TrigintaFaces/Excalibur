// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

var connection = Environment.GetEnvironmentVariable("COLD_ARCHIVE_CONNECTION")
    ?? throw new InvalidOperationException("Set COLD_ARCHIVE_CONNECTION to the test storage account.");
var container = Environment.GetEnvironmentVariable("COLD_ARCHIVE_CONTAINER")
    ?? throw new InvalidOperationException("Set COLD_ARCHIVE_CONTAINER to an isolated test container.");
// Google Cloud Storage is absent on purpose: that provider is not supported under Native AOT and refuses to
// register there, which GcsColdStoreAotRefusalProbe verifies.
var backend = Environment.GetEnvironmentVariable("COLD_ARCHIVE_PROVIDER") ?? "azure";
if (backend is not ("azure" or "s3")) { throw new InvalidOperationException("Provider must be azure or s3."); }
using var s3 = backend == "s3" ? new Amazon.S3.AmazonS3Client("test", "test", new Amazon.S3.AmazonS3Config
{ ServiceURL = connection, ForcePathStyle = true, UseHttp = true, Timeout = TimeSpan.FromSeconds(15), MaxErrorRetry = 1 }) : null;
if (s3 is not null) { await s3.PutBucketAsync(container); }
void Register(IEventSourcingBuilder es, ColdArchiveLayout layout)
{
    if (s3 is not null) { es.UseAwsS3ColdEventStore(b => b.Client(s3).BucketName(container).KeyPrefix("probe").Layout(layout)); }
    else { es.UseAzureBlobColdEventStore(b => b.ConnectionString(connection).ContainerName(container).CreateContainerIfNotExists(true).Layout(layout)); }
}
var services = new ServiceCollection();
services.AddLogging();
services.AddExcalibur(x => x.AddEventSourcing(es => Register(es, ColdArchiveLayout.TypedV2)));
await using var provider = services.BuildServiceProvider();
var cold = provider.GetRequiredService<IColdEventStore>();
var range = cold as IColdEventStoreRangeReader ?? throw new InvalidOperationException("Missing range capability.");
var tenant = KeyedTenantPartition.Scoped("native-tenant");
var id = Guid.NewGuid().ToString("N");
StoredEvent[] events = Enumerable.Range(0, 100).Select(index => new StoredEvent(
    $"event-{index}", id, "Order", "Created", [(byte)index], null, index, DateTimeOffset.UnixEpoch)
    { TenantId = tenant.TenantId }).ToArray();
var legacyServices = new ServiceCollection();
legacyServices.AddLogging();
legacyServices.AddExcalibur(x => x.AddEventSourcing(es => Register(es, ColdArchiveLayout.Legacy)));
await using var legacyProvider = legacyServices.BuildServiceProvider();
var legacy = legacyProvider.GetRequiredService<IColdEventStore>();
await legacy.WriteAsync(tenant, id, "Order", events[..^1], CancellationToken.None);
var migration = (IColdEventStoreMigration)cold;
await migration.ActivateTypedLayoutAsync(CancellationToken.None);
await migration.MigrateAsync(tenant, id, "Order", CancellationToken.None);
var watermark = await cold.WriteAsync(tenant, id, "Order", [events[^1]], CancellationToken.None);
if (watermark != 99) { throw new InvalidOperationException("Incorrect durable prefix."); }
var page = await range.ReadRangeAsync(tenant, id, "Order", 49, 51, 2, CancellationToken.None);
if (page.Count != 2 || page[0].Version != 50 || page[1].Version != 51
    || page[0].EventData is not [50] || page[1].EventData is not [51])
{ throw new InvalidOperationException("Incorrect bounded archive result."); }
page[0].EventData![0] = 0;
var again = await range.ReadRangeAsync(tenant, id, "Order", 49, 50, 1, CancellationToken.None);
if (again[0].EventData is not [50]) { throw new InvalidOperationException("Read buffers were not detached."); }
var retainedKey = $"{ColdStorageKey.TenantSegment(tenant)}/{ColdStorageKey.AggregateSegment(id)}";
if (s3 is not null)
{
    retainedKey = "probe/" + retainedKey + "/events.json.gz";
    _ = await s3.GetObjectMetadataAsync(container, retainedKey);
    await s3.DeleteObjectAsync(container, retainedKey);
}
else { await new Azure.Storage.Blobs.BlobContainerClient(connection, container).GetBlobClient(retainedKey + ".json.gz").DeleteAsync(); }
var refused = false;
try { _ = await range.ReadRangeAsync(tenant, id, "Order", 49, 50, 1, CancellationToken.None); }
catch (InvalidOperationException) { refused = true; }
if (!refused) { throw new InvalidOperationException("Missing migration evidence was accepted."); }
Console.WriteLine($"PASS public {backend} migrated archive range: retained baseline, appended tail, exact range, detached payloads and missing-baseline refusal.");
