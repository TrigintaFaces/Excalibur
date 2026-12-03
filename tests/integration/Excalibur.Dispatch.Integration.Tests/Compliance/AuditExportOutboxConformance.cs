// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text;

using Excalibur.AuditLogging;
using Excalibur.Compliance;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// The durable audit export arms, run against every relational audit store that forwards to exporters, each on
/// its REAL database and resolved through that provider's production registration.
/// </summary>
/// <remarks>
/// The arms pin the shared protocol: the row and its export intents commit together, a forwarder delivers each
/// intent to its exporter, a failing exporter is retried and then dead-lettered without touching the row, a hung
/// exporter delays only itself, intents for an exporter this process lacks are left alone, a claimant whose lease
/// lapsed cannot deliver or settle its successor's intent, retention purges intents with their events, and the
/// forwarder refuses to start without its table. Each provider's outbox table is created from its shipped script,
/// so the DDL a consumer applies is the DDL under test.
/// </remarks>
public abstract class AuditExportOutboxConformance : IAsyncLifetime
{
	/// <summary>The outbox table name this suite configures (unquoted).</summary>
	protected const string OutboxTable = "audit_export_outbox_test";

	/// <summary>An outbox table name no script creates.</summary>
	protected const string AbsentOutboxTable = "audit_export_outbox_absent";

	public async ValueTask InitializeAsync()
	{
		AssertInfrastructureAvailable();
		await EnsureSchemaAsync().ConfigureAwait(false);
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	/// <summary>Fails the arm when the provider's container is not running: these arms are never skipped.</summary>
	protected abstract void AssertInfrastructureAvailable();

	/// <summary>Creates the audit and outbox tables (the outbox from the shipped script) and empties both.</summary>
	protected abstract Task EnsureSchemaAsync();

	/// <summary>Registers the provider's audit store.</summary>
	protected abstract void AddStore(IServiceCollection services);

	/// <summary>Registers the provider's durable export.</summary>
	protected abstract void AddExport(IServiceCollection services, Action<AuditExportOptions> configure);

	protected abstract Task<int> CountIntentsAsync(string eventId);

	protected abstract Task<int> CountAuditRowsAsync(string eventId);

	protected abstract Task<IntentRow> ReadIntentAsync(string eventId, string exporter);

	/// <summary>Stands in for the passage of the backoff, so the arm does not wait on the wall clock.</summary>
	protected abstract Task MakeDueAsync();

	/// <summary>Stands in for the passage of the lease.</summary>
	protected abstract Task ExpireLeasesAsync();

	/// <summary>Replaces an intent's payload with text that is not an audit event.</summary>
	protected abstract Task CorruptPayloadAsync(string eventId);

	/// <summary>Holds a row lock on the event's intents, in an open transaction, until disposed.</summary>
	protected abstract Task<IAsyncDisposable> LockIntentsAsync(string eventId);

	[Fact]
	public async Task Deliver_a_stored_event_to_every_registered_exporter()
	{
		var siem = new RecordingExporter("siem");
		var archive = new RecordingExporter("archive");
		await using var provider = BuildProvider(siem, archive);
		var store = provider.GetRequiredService<IAuditStore>();

		var stored = await store.StoreAsync(NewEvent("export-1"), CancellationToken.None).ConfigureAwait(false);
		(await CountIntentsAsync("export-1").ConfigureAwait(false)).ShouldBe(2, "one intent per exporter, committed with the row");

		_ = await Forwarder(provider).RunOnceAsync(CancellationToken.None).ConfigureAwait(false);

		siem.Received.Single().EventId.ShouldBe("export-1");
		archive.Received.Single().EventId.ShouldBe("export-1");
		siem.Received.Single().EventHash.ShouldBe(stored.EventHash, "the exporter receives the record as stored, tag included");
		(await CountIntentsAsync("export-1").ConfigureAwait(false)).ShouldBe(0, "a delivered intent is removed");
	}

	[Fact]
	public async Task Retry_then_dead_letter_a_failing_exporter_without_touching_the_record_or_its_sibling()
	{
		var healthy = new RecordingExporter("healthy");
		var broken = new RecordingExporter("broken") { Throw = true };
		await using var provider = BuildProvider(healthy, broken);
		var store = provider.GetRequiredService<IAuditStore>();
		var forwarder = Forwarder(provider);

		_ = await store.StoreAsync(NewEvent("export-2"), CancellationToken.None).ConfigureAwait(false);

		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		healthy.Received.Count.ShouldBe(1, "a broken exporter must not block another exporter's delivery");
		var afterFirst = await ReadIntentAsync("export-2", "broken").ConfigureAwait(false);
		afterFirst.Attempts.ShouldBe(1);
		afterFirst.DeadLetteredAt.ShouldBeNull("one failure is a retry, not a dead letter");

		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		broken.Calls.ShouldBe(1, "a failed intent waits out its backoff before it is retried");

		await MakeDueAsync().ConfigureAwait(false);
		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		var afterSecond = await ReadIntentAsync("export-2", "broken").ConfigureAwait(false);
		afterSecond.Attempts.ShouldBe(2);
		_ = afterSecond.DeadLetteredAt.ShouldNotBeNull("MaxAttempts reached: the intent is dead-lettered and kept");
		afterSecond.LastError.ShouldNotBeNull().ShouldContain("exporter down");

		await MakeDueAsync().ConfigureAwait(false);
		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		broken.Calls.ShouldBe(2, "a dead-lettered intent is never retried");

		(await store.GetByIdAsync("export-2", CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull("exporter failure never loses the audit record");
	}

	[Fact]
	public async Task Abandon_an_exporter_that_never_returns_without_delaying_its_sibling()
	{
		// The healthy exporter completes only once the hung one is in flight, so the arm holds whatever order the
		// store returns claimed intents in: delivered one after another, the healthy exporter either waits for a
		// hung call that never starts or is not reached until the lease has run out.
		var hung = new RecordingExporter("hung") { Hang = true };
		var healthy = new RecordingExporter("healthy") { WaitFor = hung.Started.Task };
		await using var provider = BuildProvider(OutboxTable, TimeSpan.FromSeconds(6), hung, healthy);
		var store = provider.GetRequiredService<IAuditStore>();
		_ = await store.StoreAsync(NewEvent("export-6"), CancellationToken.None).ConfigureAwait(false);

		var pass = Forwarder(provider).RunOnceAsync(CancellationToken.None);
		await healthy.FirstDelivery.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
		pass.IsCompleted.ShouldBeFalse("the healthy exporter was delivered while the hung one was still in flight");

		(await Task.WhenAny(pass, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false))
			.ShouldBe(pass, "the pass must end although the exporter ignores cancellation and never returns");
		_ = await pass.ConfigureAwait(false);

		healthy.Received.Count.ShouldBe(1);
		(await ReadIntentAsync("export-6", "hung").ConfigureAwait(false)).LastError
			.ShouldNotBeNull().ShouldContain("did not finish within the lease");
	}

	[Fact]
	public async Task Leave_intents_for_an_exporter_this_process_does_not_have()
	{
		await using (var writer = BuildProvider(new RecordingExporter("siem"), new RecordingExporter("added-later")))
		{
			_ = await writer.GetRequiredService<IAuditStore>()
				.StoreAsync(NewEvent("export-7"), CancellationToken.None).ConfigureAwait(false);
		}

		var siem = new RecordingExporter("siem");
		await using var older = BuildProvider(siem);
		_ = await Forwarder(older).RunOnceAsync(CancellationToken.None).ConfigureAwait(false);

		siem.Received.Count.ShouldBe(1, "liveness: the exporter this process has is still delivered");
		var untouched = await ReadIntentAsync("export-7", "added-later").ConfigureAwait(false);
		untouched.Attempts.ShouldBe(0, "a process without the exporter must neither attempt nor dead-letter its intent");
		untouched.DeadLetteredAt.ShouldBeNull();
	}

	[Fact]
	public async Task Roll_back_the_record_when_its_export_intents_cannot_be_written()
	{
		// No outbox table: the intent insert fails inside the audit row's transaction.
		await using var provider = BuildProvider(AbsentOutboxTable, new RecordingExporter("siem"));
		var store = provider.GetRequiredService<IAuditStore>();

		var refused = await Record.ExceptionAsync(
			() => store.StoreAsync(NewEvent("export-3"), CancellationToken.None)).ConfigureAwait(false);
		_ = refused.ShouldBeAssignableTo<System.Data.Common.DbException>("the intent insert must fail inside the write");

		(await CountAuditRowsAsync("export-3").ConfigureAwait(false))
			.ShouldBe(0, "a record is never stored without being queued for export");
	}

	[Fact]
	public async Task Write_no_intents_when_the_record_itself_is_refused()
	{
		var siem = new RecordingExporter("siem");
		await using var provider = BuildProvider(siem);
		var store = provider.GetRequiredService<IAuditStore>();

		_ = await store.StoreAsync(NewEvent("export-4"), CancellationToken.None).ConfigureAwait(false);
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.StoreAsync(NewEvent("export-4"), CancellationToken.None)).ConfigureAwait(false);

		(await CountIntentsAsync("export-4").ConfigureAwait(false))
			.ShouldBe(1, "an intent is never queued for a record that was not stored");
	}

	[Fact]
	public async Task Refuse_to_let_a_lapsed_claimant_deliver_or_settle_its_successors_intent()
	{
		var siem = new RecordingExporter("siem");
		await using var provider = BuildProvider(siem);
		var store = provider.GetRequiredService<IAuditStore>();
		var outbox = provider.GetRequiredService<IAuditExportOutbox>();

		_ = await store.StoreAsync(NewEvent("export-5"), CancellationToken.None).ConfigureAwait(false);
		var first = (await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).Single(i => i.EventId == "export-5");

		await ExpireLeasesAsync().ConfigureAwait(false);
		(await outbox.RenewAsync(first, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("a claim whose lease lapsed must not go on to deliver");
		var second = (await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).Single(i => i.EventId == "export-5");
		second.ClaimToken.ShouldNotBe(first.ClaimToken);

		(await outbox.FailAsync(first, "late failure", permanent: true, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		(await outbox.CompleteAsync(first, CancellationToken.None).ConfigureAwait(false)).ShouldBe(0);
		(await ReadIntentAsync("export-5", "siem").ConfigureAwait(false)).DeadLetteredAt
			.ShouldBeNull("the lapsed claimant's settlement must not land on the successor's claim");

		(await outbox.RenewAsync(second, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue("the current claim still holds it");
		(await outbox.CompleteAsync(second, CancellationToken.None).ConfigureAwait(false)).ShouldBe(1, "the current claimant settles it");
	}

	[Fact]
	public async Task Dead_letter_an_intent_whose_every_attempt_was_claimed_and_never_settled()
	{
		await using var provider = BuildProvider(new RecordingExporter("siem"));
		var outbox = provider.GetRequiredService<IAuditExportOutbox>();
		_ = await provider.GetRequiredService<IAuditStore>()
			.StoreAsync(NewEvent("export-8"), CancellationToken.None).ConfigureAwait(false);

		// Two claims that are never settled: the shape of a delivery that crashes the process each time.
		for (var i = 0; i < 2; i++)
		{
			(await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).ShouldContain(x => x.EventId == "export-8");
			await ExpireLeasesAsync().ConfigureAwait(false);
		}

		(await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).ShouldNotContain(x => x.EventId == "export-8");
		_ = (await ReadIntentAsync("export-8", "siem").ConfigureAwait(false)).DeadLetteredAt
			.ShouldNotBeNull("an intent that has used every attempt is dead-lettered, not reclaimed forever");
	}

	[Fact]
	public async Task Dead_letter_an_undecodable_intent_at_once_and_never_retry_it()
	{
		var siem = new RecordingExporter("siem");
		await using var provider = BuildProvider(siem);
		var forwarder = Forwarder(provider);
		_ = await provider.GetRequiredService<IAuditStore>()
			.StoreAsync(NewEvent("export-11"), CancellationToken.None).ConfigureAwait(false);
		await CorruptPayloadAsync("export-11").ConfigureAwait(false);

		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		var row = await ReadIntentAsync("export-11", "siem").ConfigureAwait(false);
		_ = row.DeadLetteredAt.ShouldNotBeNull("a payload that cannot be read will never deliver");
		row.Attempts.ShouldBe(1, "dead-lettered on its first attempt, below MaxAttempts");

		await MakeDueAsync().ConfigureAwait(false);
		_ = await forwarder.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
		(await ReadIntentAsync("export-11", "siem").ConfigureAwait(false)).Attempts
			.ShouldBe(1, "a dead-lettered intent is never claimed again, whatever its attempt count");
		siem.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task Delete_an_events_intents_when_retention_purges_the_event()
	{
		await using var provider = BuildProvider(new RecordingExporter("siem"));
		var store = provider.GetRequiredService<IAuditStore>();
		var purge = store.GetService(typeof(IAuditPurgeCapability)).ShouldBeAssignableTo<IAuditPurgeCapability>()!;
		_ = await store.StoreAsync(NewEvent("export-9") with { Timestamp = DateTimeOffset.UtcNow.AddYears(-20) }, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("export-10"), CancellationToken.None).ConfigureAwait(false);

		_ = await purge.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddYears(-10), CancellationToken.None).ConfigureAwait(false);

		(await CountIntentsAsync("export-9").ConfigureAwait(false)).ShouldBe(0, "an intent carries a copy of the purged event");
		(await CountIntentsAsync("export-10").ConfigureAwait(false)).ShouldBe(1, "liveness: a retained event keeps its intent");
	}

	/// <summary>
	/// The contract behind the encrypting decorator: an exporter receives what the store holds, so encrypted
	/// fields reach it encrypted. An audit export is a third-party sink, and shipping decrypted personal data to it
	/// by default would undo the minimisation the encryption exists for.
	/// </summary>
	/// <remarks>
	/// RED input: any change that decrypts before export, or exports from the decorator rather than the store,
	/// hands the exporter the plaintext this arm forbids. Liveness: the decorator still reads its own
	/// record back in the clear, so the ciphertext the exporter received is the stored, decryptable value.
	/// </remarks>
	[Fact]
	public async Task Deliver_encrypted_fields_encrypted_behind_the_encrypting_decorator()
	{
		using var keys = new Excalibur.Compliance.Encryption.InMemoryKeyManagementProvider(
			Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Compliance.Encryption.InMemoryKeyManagementProvider>.Instance);
		// The reason field, not the default actor id and IP address: the shipped SQL Server schema's ActorId (256)
		// and IpAddress (45) columns cannot hold an encrypted value, which is a schema matter outside this contract.
		var encryptionOptions = new Excalibur.AuditLogging.Encryption.AuditEncryptionOptions
		{
			EncryptActorId = false,
			EncryptIpAddress = false,
			EncryptReason = true,
		};
		_ = await keys.RotateKeyAsync(
				"audit-export-key", Excalibur.Compliance.EncryptionAlgorithm.Aes256Gcm, encryptionOptions.EncryptionPurpose,
				expiresAt: null, CancellationToken.None)
			.ConfigureAwait(false);
		using var encryption = new Excalibur.Compliance.Encryption.AesGcmEncryptionProvider(
			keys, Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Compliance.Encryption.AesGcmEncryptionProvider>.Instance);

		var siem = new RecordingExporter("siem");
		await using var provider = BuildProvider(OutboxTable, TimeSpan.FromMinutes(5), [siem], services =>
		{
			_ = services.AddSingleton<Excalibur.Compliance.IEncryptionProvider>(encryption);
			_ = services.UseAuditLogEncryption(o =>
			{
				o.EncryptActorId = false;
				o.EncryptIpAddress = false;
				o.EncryptReason = true;
			});
		});
		var store = provider.GetRequiredService<IAuditStore>();
		_ = store.ShouldBeOfType<Excalibur.AuditLogging.Encryption.EncryptingAuditEventStore>(
			"the premise: the production registration put the decorator in front of the store");

		_ = await store.StoreAsync(NewEvent("export-12") with { Reason = "alice@example.com asked for her records" }, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await Forwarder(provider).RunOnceAsync(CancellationToken.None).ConfigureAwait(false);

		var exported = siem.Received.Single();
		exported.Reason.ShouldNotBeNull().ShouldNotContain("alice", Case.Insensitive, "an exporter receives what the store holds, not the plaintext");
		(await store.GetByIdAsync("export-12", CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull().Reason.ShouldBe("alice@example.com asked for her records", "liveness: the stored value is the decryptable one");
	}

	/// <summary>
	/// SAFETY and LIVENESS of the claim under contention: an intent another claimant has locked is skipped, not
	/// waited on and not taken, while the rest are still claimed.
	/// </summary>
	/// <remarks>
	/// RED input: drop SKIP LOCKED (Postgres) or READPAST (SQL Server) and the claim blocks behind the lock.
	/// </remarks>
	[Fact]
	public async Task Skip_an_intent_another_claimant_holds_and_claim_the_rest()
	{
		await using var provider = BuildProvider(new RecordingExporter("siem"));
		var store = provider.GetRequiredService<IAuditStore>();
		var outbox = provider.GetRequiredService<IAuditExportOutbox>();
		_ = await store.StoreAsync(NewEvent("export-13"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("export-14"), CancellationToken.None).ConfigureAwait(false);

		var claimed = Array.Empty<ExportIntent>() as IReadOnlyList<ExportIntent>;
		await using (await LockIntentsAsync("export-13").ConfigureAwait(false))
		{
			var claim = outbox.ClaimAsync(CancellationToken.None);
			(await Task.WhenAny(claim, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false))
				.ShouldBe(claim, "a claim must skip a locked intent, never wait behind it");
			claimed = await claim.ConfigureAwait(false);
		}

		claimed.Select(i => i.EventId).ShouldBe(["export-14"], "the locked intent is skipped and the free one taken");
		(await ReadIntentAsync("export-13", "siem").ConfigureAwait(false)).Attempts.ShouldBe(0);
	}

	/// <summary>A claim takes at most the batch size, however many intents are due.</summary>
	[Fact]
	public async Task Claim_no_more_than_the_batch_size()
	{
		await using var provider = BuildProvider(OutboxTable, TimeSpan.FromMinutes(5), [new RecordingExporter("siem")],
			services => services.Configure<AuditExportOptions>(o => o.BatchSize = 2));
		var store = provider.GetRequiredService<IAuditStore>();
		for (var i = 0; i < 5; i++)
		{
			_ = await store.StoreAsync(NewEvent($"export-batch-{i}"), CancellationToken.None).ConfigureAwait(false);
		}

		var outbox = provider.GetRequiredService<IAuditExportOutbox>();
		(await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).Count.ShouldBe(2);
		(await outbox.ClaimAsync(CancellationToken.None).ConfigureAwait(false)).Count.ShouldBe(2, "liveness: the rest stay claimable");
	}

	[Fact]
	public async Task Refuse_an_exporter_name_the_outbox_cannot_hold()
	{
		await using var provider = BuildProvider(new RecordingExporter(new string('x', 201)));

		var ex = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IAuditExportOutbox>());
		ex.Message.ShouldContain("1 to 200 characters");
	}

	[Fact]
	public async Task Refuse_to_start_when_the_outbox_table_is_missing_and_start_when_it_exists()
	{
		await using (var missing = BuildProvider(AbsentOutboxTable, new RecordingExporter("siem")))
		{
			var ex = await Should.ThrowAsync<InvalidOperationException>(
				() => Forwarder(missing).StartAsync(CancellationToken.None)).ConfigureAwait(false);
			ex.Message.ShouldContain(AbsentOutboxTable);
		}

		await using var present = BuildProvider(new RecordingExporter("siem"));
		var forwarder = Forwarder(present);
		await forwarder.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await forwarder.StopAsync(CancellationToken.None).ConfigureAwait(false);
	}

	private protected static AuditExportForwarder Forwarder(IServiceProvider provider) =>
		provider.GetServices<IHostedService>().OfType<AuditExportForwarder>().Single();

	protected static AuditEvent NewEvent(string id) => new()
	{
		EventId = id,
		EventType = AuditEventType.DataAccess,
		Action = "read",
		Outcome = AuditOutcome.Success,
		Timestamp = DateTimeOffset.UtcNow,
		ActorId = "actor-1",
	};

	protected ServiceProvider BuildProvider(params IAuditLogExporter[] exporters) => BuildProvider(OutboxTable, exporters);

	private ServiceProvider BuildProvider(string outboxTable, params IAuditLogExporter[] exporters) =>
		BuildProvider(outboxTable, TimeSpan.FromMinutes(5), exporters);

	private ServiceProvider BuildProvider(string outboxTable, TimeSpan lease, params IAuditLogExporter[] exporters) =>
		BuildProvider(outboxTable, lease, exporters, extra: null);

	private ServiceProvider BuildProvider(
		string outboxTable, TimeSpan lease, IAuditLogExporter[] exporters, Action<IServiceCollection>? extra)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IOptions<AuditIntegrityOptions>>(Microsoft.Extensions.Options.Options.Create(
			new AuditIntegrityOptions { SigningKey = Encoding.UTF8.GetBytes("export-test-signing-key-0123456789abcdef"), KeyId = "test" }));
		AddStore(services);
		extra?.Invoke(services);
		foreach (var exporter in exporters)
		{
			_ = services.AddSingleton(exporter);
		}

		AddExport(services, o =>
		{
			o.TableName = outboxTable;
			o.MaxAttempts = 2;
			o.RetryBaseDelay = TimeSpan.FromHours(1);
			o.LeaseDuration = lease;
		});
		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
	}

	protected sealed class IntentRow
	{
		public int Attempts { get; init; }

		public DateTimeOffset? DeadLetteredAt { get; init; }

		public string? LastError { get; init; }
	}

	protected sealed class RecordingExporter(string name) : IAuditLogExporter
	{
		private int _calls;

		public string Name { get; } = name;

		public bool Throw { get; init; }

		/// <summary>Gets a value indicating whether the exporter never returns and ignores cancellation.</summary>
		public bool Hang { get; init; }

		public ConcurrentQueue<AuditEvent> ReceivedQueue { get; } = new();

		public TaskCompletionSource FirstDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		/// <summary>Gets a task that completes when this exporter is first called.</summary>
		public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		/// <summary>Gets a task this exporter waits on, briefly, before it reports success.</summary>
		public Task? WaitFor { get; init; }

		public IReadOnlyList<AuditEvent> Received => [.. ReceivedQueue];

		public int Calls => _calls;

		public async Task<AuditExportResult> ExportAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _calls);
			_ = Started.TrySetResult();
			if (WaitFor is not null && await Task.WhenAny(WaitFor, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None)).ConfigureAwait(false) != WaitFor)
			{
				return new AuditExportResult { Success = false, EventId = auditEvent.EventId, ExportedAt = DateTimeOffset.UtcNow, ErrorMessage = "sibling never started" };
			}

			if (Throw)
			{
				throw new InvalidOperationException("exporter down");
			}

			if (Hang)
			{
				return await new TaskCompletionSource<AuditExportResult>().Task.ConfigureAwait(false);
			}

			ReceivedQueue.Enqueue(auditEvent);
			_ = FirstDelivery.TrySetResult();
			return new AuditExportResult { Success = true, EventId = auditEvent.EventId, ExportedAt = DateTimeOffset.UtcNow };
		}

		public Task<AuditExportBatchResult> ExportBatchAsync(IReadOnlyList<AuditEvent> auditEvents, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<AuditExporterHealthResult> CheckHealthAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}
}
