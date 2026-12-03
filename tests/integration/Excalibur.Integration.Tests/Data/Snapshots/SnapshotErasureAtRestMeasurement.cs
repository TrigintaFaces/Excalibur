// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Erasure;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Integration.Tests.Data.Snapshots;

/// <summary>One snapshot as the store holds it at rest, read with the provider's own client.</summary>
/// <param name="StorageKey">The tenant term or composed key the row is stored under.</param>
/// <param name="HasPayload">Whether the row still carries snapshot bytes.</param>
public sealed record RawSnapshotRow(string StorageKey, bool HasPayload);

/// <summary>
/// Measures whether erasing a data subject removes that subject's snapshot from the row a snapshot
/// writer actually wrote, for one snapshot store, through the consumer's composition.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here is hand-built. The host is the public registration: GDPR erasure with its scheduler, an
/// erasure-capable event store, a snapshot trigger, a repository, and the provider's own snapshot store
/// registration. The snapshot is written by <c>IEventSourcedRepository.SaveAsync</c> and the erasure is
/// submitted to <see cref="IErasureService"/> and executed by the hosted scheduler.
/// </para>
/// <para>
/// The observation is the provider's raw client, never <c>GetLatestSnapshotAsync</c> and never the
/// repository: the load path refuses to serve a snapshot for an erased aggregate, so a read through the
/// framework reports the same absence whether the row was deleted or merely hidden.
/// </para>
/// <para>
/// Safety is paired with liveness in both arms: the erased subject's row is gone, and a subject that was
/// not erased keeps its row. A delete that removed everything, or a store nobody wrote to, fails the second.
/// </para>
/// </remarks>
public abstract class SnapshotErasureAtRestMeasurement
{
	private const string TenantA = "tenant-a";
	private const string TenantB = "tenant-b";

	private static readonly string Pepper = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
	private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);

	private readonly SqlServerEventStoreContainerFixture _events;

	/// <summary>Initializes the measurement over the shared SQL Server event store.</summary>
	/// <param name="events">The event store container.</param>
	protected SnapshotErasureAtRestMeasurement(SqlServerEventStoreContainerFixture events) => _events = events;

	/// <summary>Gets the provider name printed in the result line.</summary>
	protected abstract string StoreName { get; }

	/// <summary>Gets a value indicating whether the store is registered before event sourcing rather than after.</summary>
	protected virtual bool RegisterStoreBeforeEventSourcing => false;

	/// <summary>Registers the snapshot store on the service collection, the way a consumer does.</summary>
	/// <param name="services">The host's services.</param>
	protected virtual void AddSnapshotStore(IServiceCollection services)
	{
	}

	/// <summary>Registers the snapshot store on the event sourcing builder, for providers that register there.</summary>
	/// <param name="events">The event sourcing builder.</param>
	protected virtual void UseSnapshotStore(IEventSourcingBuilder events)
	{
	}

	/// <summary>Reads every stored snapshot for an aggregate id, across all tenants, with the raw client.</summary>
	/// <param name="provider">The host, for a store that has no client other than itself.</param>
	/// <param name="aggregateId">The aggregate id.</param>
	/// <returns>The rows at rest.</returns>
	protected abstract Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId);

	/// <summary>Prepares the snapshot container and removes rows left by an earlier arm.</summary>
	/// <returns>A task that completes when the store is ready.</returns>
	protected virtual Task PrepareStoreAsync() => Task.CompletedTask;

	/// <summary>
	/// A single-tenant host, the default a consumer gets: the erased subject's snapshot is gone at rest and
	/// another subject's snapshot is still there.
	/// </summary>
	/// <returns>A task that completes when the arm has run.</returns>
	protected async Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest()
	{
		await ReadyAsync().ConfigureAwait(false);
		await using var provider = BuildHost(multiTenant: false);

		var hasher = provider.GetRequiredService<IDataSubjectHasher>();
		var erasedSubject = "subject-erased-" + Guid.NewGuid().ToString("N");
		var keptSubject = "subject-kept-" + Guid.NewGuid().ToString("N");
		var erasedId = hasher.HashDataSubjectId(erasedSubject);
		var keptId = hasher.HashDataSubjectId(keptSubject);

		await RegisterEventStoreLocationAsync(provider).ConfigureAwait(false);
		await SaveWithSnapshotAsync(provider, erasedId).ConfigureAwait(false);
		await SaveWithSnapshotAsync(provider, keptId).ConfigureAwait(false);

		var written = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		NoteWriter("single-tenant", written, provider);
		written.Count(static r => r.HasPayload).ShouldBe(
			1, "precondition: the framework's own save path wrote one payload-bearing snapshot for the subject");

		var status = await EraseAsync(provider, erasedSubject, tenant: null).ConfigureAwait(false);

		var after = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		var kept = await ReadRawAsync(provider, keptId).ConfigureAwait(false);
		Report("single-tenant", written, provider, status, after, kept);

		after.Count(static r => r.HasPayload).ShouldBe(
			0, $"an erased subject's snapshot payload is still at rest in {StoreName}; erasure status {status.Status}");
		kept.Count(static r => r.HasPayload).ShouldBe(
			1, "a subject that was not erased must keep its snapshot");
		status.Status.ShouldBe(ErasureRequestStatus.Completed, status.ErrorMessage);
	}

	/// <summary>
	/// A multi-tenant host with two tenants: erasing a subject in one tenant removes that tenant's snapshot
	/// and leaves the other tenant's snapshot for a different aggregate where it was.
	/// </summary>
	/// <returns>A task that completes when the arm has run.</returns>
	protected async Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept()
	{
		await ReadyAsync().ConfigureAwait(false);
		await using var provider = BuildHost(multiTenant: true);

		var hasher = provider.GetRequiredService<IDataSubjectHasher>();
		var erasedSubject = "subject-erased-" + Guid.NewGuid().ToString("N");
		var keptSubject = "subject-kept-" + Guid.NewGuid().ToString("N");
		string erasedId;
		string keptId;

		using (TenantContextHolder.BeginScope(TenantA))
		{
			erasedId = hasher.HashDataSubjectId(erasedSubject);
			await RegisterEventStoreLocationAsync(provider).ConfigureAwait(false);
			await SaveWithSnapshotAsync(provider, erasedId).ConfigureAwait(false);
		}

		using (TenantContextHolder.BeginScope(TenantB))
		{
			keptId = hasher.HashDataSubjectId(keptSubject);
			await RegisterEventStoreLocationAsync(provider).ConfigureAwait(false);
			await SaveWithSnapshotAsync(provider, keptId).ConfigureAwait(false);
		}

		var written = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		NoteWriter("multi-tenant", written, provider);
		written.Count(static r => r.HasPayload).ShouldBe(
			1, "precondition: tenant A's save wrote one payload-bearing snapshot for the subject");

		var status = await EraseAsync(provider, erasedSubject, TenantA).ConfigureAwait(false);

		var after = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		var kept = await ReadRawAsync(provider, keptId).ConfigureAwait(false);
		Report("multi-tenant", written, provider, status, after, kept);

		after.Count(static r => r.HasPayload).ShouldBe(
			0, $"tenant A's erased subject still has a snapshot payload at rest in {StoreName}; erasure status {status.Status}");
		kept.Count(static r => r.HasPayload).ShouldBe(
			1, "tenant B's snapshot for a different aggregate must be untouched by tenant A's erasure");
		status.Status.ShouldBe(ErasureRequestStatus.Completed, status.ErrorMessage);
	}

	/// <summary>
	/// A consumer who writes snapshots through a snapshot manager of their own, built over the registered
	/// <see cref="ISnapshotStore"/>: the erasure must reach the store that manager wrote to.
	/// </summary>
	/// <returns>A task that completes when the arm has run.</returns>
	protected async Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest()
	{
		await ReadyAsync().ConfigureAwait(false);
		await using var provider = BuildHost(multiTenant: false, consumerManager: true);

		var hasher = provider.GetRequiredService<IDataSubjectHasher>();
		var erasedSubject = "subject-erased-" + Guid.NewGuid().ToString("N");
		var keptSubject = "subject-kept-" + Guid.NewGuid().ToString("N");
		var erasedId = hasher.HashDataSubjectId(erasedSubject);
		var keptId = hasher.HashDataSubjectId(keptSubject);

		await RegisterEventStoreLocationAsync(provider).ConfigureAwait(false);
		await SaveWithSnapshotAsync(provider, erasedId).ConfigureAwait(false);
		await SaveWithSnapshotAsync(provider, keptId).ConfigureAwait(false);

		var written = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		NoteWriter("single-tenant/consumer-manager", written, provider);
		written.Count(static r => r.HasPayload).ShouldBe(
			1, "precondition: the consumer's manager wrote one payload-bearing snapshot through the registered store");

		var status = await EraseAsync(provider, erasedSubject, tenant: null).ConfigureAwait(false);

		var after = await ReadRawAsync(provider, erasedId).ConfigureAwait(false);
		var kept = await ReadRawAsync(provider, keptId).ConfigureAwait(false);
		Report("single-tenant/consumer-manager", written, provider, status, after, kept);

		after.Count(static r => r.HasPayload).ShouldBe(
			0, $"an erased subject's snapshot payload is still at rest in {StoreName}; erasure status {status.Status}");
		kept.Count(static r => r.HasPayload).ShouldBe(1, "a subject that was not erased must keep its snapshot");
	}

	private async Task ReadyAsync()
	{
		_events.DockerAvailable.ShouldBeTrue("erasure is a legal obligation; this arm must never be skipped");
		await _events.EnsureInitializedAsync().ConfigureAwait(false);
		await _events.CleanupTableAsync().ConfigureAwait(false);
		await PrepareStoreAsync().ConfigureAwait(false);
	}

	private ServiceProvider BuildHost(bool multiTenant, bool consumerManager = false)
	{
		var services = new ServiceCollection();
		if (consumerManager || RegisterStoreBeforeEventSourcing)
		{
			// A consumer who registers the store first and writes snapshots through a manager of their own,
			// constructed over the registered ISnapshotStore.
			AddSnapshotStore(services);
		}

		_ = services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));

		_ = services.AddGdprErasure(static o =>
		{
			o.MinimumGracePeriod = TimeSpan.Zero;
			o.Retention.SigningKey = SigningKey;
		});
		_ = services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = Pepper);
		_ = services.Configure<KeyDurabilityOptions>(
			static o => o.AllowVolatileKeyProvider = true);
		_ = services.AddInMemoryErasureStore();
		_ = services.AddNoLegalHolds();
		_ = services.AddDataInventoryService();
		_ = services.AddInMemoryDataInventoryStore();
		_ = services.AddErasureScheduler(static o => o.PollingInterval = TimeSpan.FromMilliseconds(200));

		_ = services.AddSingleton<ErasureTermRecorder>();
		_ = services.AddSqlServerEventStore(
			() => _events.CreateConnection(), _events.SchemaName, _events.TableName);

		_ = services.AddExcaliburEventSourcing(events =>
		{
			_ = events.RegisterEventTypes<ProbeChanged>();
			_ = events.UseEventStoreErasure<HashIsAggregateIdMapping>();

			// The smallest registration that produces a snapshot: a trigger. It is also what registers the
			// framework's own snapshot manager; a host that configures no trigger has none and never snapshots.
			_ = events.UseIntervalSnapshots(1);
			UseSnapshotStore(events);
			if (consumerManager)
			{
				_ = events.UseSnapshotManager<StoreBackedSnapshotManager>();
			}

			_ = events.AddRepository<ProbeAggregate, string>(static id => new ProbeAggregate(id));
		});
		if (!consumerManager && !RegisterStoreBeforeEventSourcing)
		{
			AddSnapshotStore(services);
		}

		if (multiTenant)
		{
			// The ambient tenant context with a tenant required on every operation. This is the registration
			// the row-discriminator composition itself makes; that composition is not used here because it
			// refuses the in-memory erasure store at registration, before any snapshot is written.
			_ = services.AddTenantContext(static o => o.RequireTenant = true);
		}

		return services.BuildServiceProvider();
	}

	private static async Task SaveWithSnapshotAsync(IServiceProvider provider, string aggregateId)
	{
		var repository = provider.GetRequiredService<IEventSourcedRepository<ProbeAggregate, string>>();
		var aggregate = new ProbeAggregate(aggregateId);
		aggregate.Change("personal data of " + aggregateId);
		_ = await repository.SaveAsync(aggregate, CancellationToken.None).ConfigureAwait(false);
		aggregate.Change("more personal data of " + aggregateId);
		_ = await repository.SaveAsync(aggregate, CancellationToken.None).ConfigureAwait(false);
	}

	private Task RegisterEventStoreLocationAsync(IServiceProvider provider) =>
		provider.GetRequiredService<IDataInventoryService>().RegisterDataLocationAsync(
			new DataLocationRegistration
			{
				TableName = _events.TableName,
				FieldName = "EventData",
				DataCategory = nameof(PersonalDataCategory.General),
				DataSubjectIdColumn = "AggregateId",
				IdType = DataSubjectIdType.UserId,
				StoreKind = DataStoreKind.EventStore,
				KeyIdColumn = "EncryptionKeyId",
				Description = "Event payloads written for a data subject's aggregate stream.",
			},
			CancellationToken.None);

	private static async Task<ErasureStatus> EraseAsync(IServiceProvider provider, string subject, string? tenant)
	{
		var service = provider.GetRequiredService<IErasureService>();
		ErasureResult submitted;
		using (tenant is null ? null : TenantContextHolder.BeginScope(tenant))
		{
			submitted = await service.RequestErasureAsync(
				new ErasureRequest
				{
					DataSubjectId = subject,
					IdType = DataSubjectIdType.UserId,
					LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
					RequestedBy = "snapshot-erasure-measurement",
					GracePeriodOverride = TimeSpan.Zero,
				},
				CancellationToken.None).ConfigureAwait(false);
		}

		submitted.Status.ShouldBe(ErasureRequestStatus.Scheduled, "the request must be accepted for the arm to mean anything");

		// The scheduler runs as a host runs it, with no ambient tenant of its own.
		// The scheduler alone is started, for two reasons that are about this harness and not the stores.
		// Every arm keeps its events in SQL Server so the snapshot store is the only variable, and a host
		// that also registers a second provider's event store is refused by the event sourcing startup
		// check. And on a tenant-required host the erasure startup validator reads the data inventory with
		// no ambient tenant and stops the host before the scheduler runs.
		var hosted = provider.GetServices<IHostedService>()
			.Where(static h => h.GetType().Name.Contains("Scheduler", StringComparison.Ordinal))
			.ToList();
		hosted.ShouldNotBeEmpty("the erasure scheduler must be registered, or nothing executes the request");
		foreach (var service1 in hosted)
		{
			await service1.StartAsync(CancellationToken.None).ConfigureAwait(false);
		}

		try
		{
			var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
			ErasureStatus? status = null;
			while (DateTimeOffset.UtcNow < deadline)
			{
				using (tenant is null ? null : TenantContextHolder.BeginScope(tenant))
				{
					status = await service.GetStatusAsync(submitted.RequestId, CancellationToken.None).ConfigureAwait(false);
				}

				if (status is not null
					&& status.Status is not ErasureRequestStatus.Scheduled
						and not ErasureRequestStatus.Pending
						and not ErasureRequestStatus.InProgress)
				{
					return status;
				}

				await Task.Delay(100).ConfigureAwait(false); // delay-ok: poll pacing; the loop exits on a terminal status
			}

			throw new TimeoutException($"The erasure did not reach a terminal status. Last seen: {status?.Status.ToString() ?? "none"}.");
		}
		finally
		{
			foreach (var service1 in hosted)
			{
				await service1.StopAsync(CancellationToken.None).ConfigureAwait(false);
			}
		}
	}

	private void NoteWriter(string host, IReadOnlyList<RawSnapshotRow> written, IServiceProvider provider)
	{
		if (written.Any(static r => r.HasPayload))
		{
			return;
		}

		Emit(string.Create(
			CultureInfo.InvariantCulture,
			$"MEASURED store={StoreName} host={host} writerKey=[<no snapshot was written>] "
			+ $"keyedDefaultStoreRegistered={provider.GetKeyedService<ISnapshotStore>("default") is not null}"));
	}

	private static void Emit(string line)
	{
		TestContext.Current.TestOutputHelper?.WriteLine(line);

		if (Environment.GetEnvironmentVariable("SNAPSHOT_ERASURE_MEASUREMENT_LOG") is { Length: > 0 } path)
		{
			File.AppendAllText(path, line + Environment.NewLine);
		}
	}

	private void Report(
		string host,
		IReadOnlyList<RawSnapshotRow> written,
		IServiceProvider provider,
		ErasureStatus status,
		IReadOnlyList<RawSnapshotRow> after,
		IReadOnlyList<RawSnapshotRow> kept)
	{
		var recorder = provider.GetRequiredService<ErasureTermRecorder>();
		var line = string.Create(
			CultureInfo.InvariantCulture,
			$"MEASURED store={StoreName} host={host} writerKey=[{string.Join(" | ", written.Select(static r => r.StorageKey))}] "
			+ $"erasureTenantTerm=[{recorder.Term ?? "<contributor never ran>"}] "
			+ $"keyedDefaultStoreRegistered={provider.GetKeyedService<ISnapshotStore>("default") is not null} "
			+ $"status={status.Status} payloadRowsAfterErase={after.Count(static r => r.HasPayload)} "
			+ $"otherSubjectPayloadRows={kept.Count(static r => r.HasPayload)}");
		Emit(line);
	}

	/// <summary>
	/// Records the tenant term the stores resolve while the erasure contributor is running. It is read from
	/// the same <see cref="ITenantContext"/> every snapshot store is constructed with, inside the scope the
	/// contributor opens, by the same conversion each store applies.
	/// </summary>
	private sealed class ErasureTermRecorder
	{
		public string? Term { get; set; }
	}

	private sealed class HashIsAggregateIdMapping(ITenantContext tenantContext, ErasureTermRecorder recorder)
		: IAggregateDataSubjectMapping
	{
		public Task<IReadOnlyList<AggregateReference>> GetAggregatesForDataSubjectAsync(
			string dataSubjectIdHash, string? tenantId, CancellationToken cancellationToken)
		{
			recorder.Term = TenantScope.FromContext(tenantContext).TenantId;
			return Task.FromResult<IReadOnlyList<AggregateReference>>(
				[new AggregateReference(dataSubjectIdHash, new ProbeAggregate().AggregateType)]);
		}
	}

	private sealed class StoreBackedSnapshotManager(ISnapshotStore store) : ISnapshotManager
	{
		public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(TAggregate aggregate, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport =>
			Task.FromResult(aggregate.CreateSnapshot());

		public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken cancellationToken) =>
			store.SaveSnapshotAsync(snapshot, cancellationToken).AsTask();

		public async Task<ISnapshot?> GetLatestSnapshotAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			await store.GetLatestSnapshotAsync(aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);

		public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(ISnapshot snapshot, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new()
		{
			var aggregate = new TAggregate();
			aggregate.LoadFromSnapshot(snapshot);
			return Task.FromResult(aggregate);
		}
	}

	[MessageName("Test.SnapshotErasureAtRest.ProbeChanged")]
	private sealed record ProbeChanged(string Value) : DomainEvent;

	[MessageName("SnapshotErasureProbe")]
	private sealed class ProbeAggregate : AggregateRoot<string>
	{
		public ProbeAggregate()
		{
		}

		public ProbeAggregate(string id)
			: base(id)
		{
		}

		public string Value { get; private set; } = string.Empty;

		public void Change(string value) => RaiseEvent(new ProbeChanged(value));

		public override ISnapshot CreateSnapshot() =>
			Snapshot.Create(Id, Version, Encoding.UTF8.GetBytes(Value), AggregateType);

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is not ProbeChanged changed)
			{
				return false;
			}

			Value = changed.Value;
			return true;
		}

		protected override void ApplySnapshot(ISnapshot snapshot) =>
			Value = Encoding.UTF8.GetString(snapshot.Data.Span);
	}
}
