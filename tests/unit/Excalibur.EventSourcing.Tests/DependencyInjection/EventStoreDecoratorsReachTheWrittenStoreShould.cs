// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;
using System.Text;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Observability;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// An event store decorator a host asks for is on the path events are written through, whichever side of
/// the event sourcing registration the store was registered on.
/// </summary>
/// <remarks>
/// <para>
/// The store a repository writes through is the keyed <c>default</c> one. The core also registers a plain
/// <see cref="IEventStore"/> that only forwards to it, and that forwarder is the last registration whenever
/// the store was registered before event sourcing. A decorator placed on the forwarder is resolvable and is
/// never written through.
/// </para>
/// <para>
/// Each arm proves the decorator by what it does, never by its type: encryption by reading the bytes the
/// store beneath actually holds, metrics by the measurement an append records.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventStoreDecoratorsReachTheWrittenStoreShould
{
	private const string Pii = "SENSITIVE-pii-payload-value";

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StorePersonalDataEncrypted_WhenEncryptionWasAskedFor(bool storeRegisteredFirst)
	{
		await using var provider = BuildHost(storeRegisteredFirst, static services => services.AddEventSourcingCryptoShredding());
		PrimeEncryption(provider);

		var atRest = await AppendThroughTheWrittenStoreAndReadBeneathAsync(provider);

		// SAFETY: the bytes the store holds do not contain the personal field.
		atRest.Contains(Pii, StringComparison.Ordinal).ShouldBeFalse(
			"the host asked for encryption and the event store beneath holds the personal field in plaintext");

		// LIVENESS: the same store, read back through the path a repository reads through, yields the field.
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var loaded = await store.LoadAsync("agg-1", "Subject", CancellationToken.None);
		var serializer = provider.GetRequiredService<IEventSerializer>();
		((SubjectRegistered)serializer.DeserializeEvent(loaded[0].EventData, typeof(SubjectRegistered))).FullName.ShouldBe(Pii);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StorePersonalDataInPlaintext_WhenNoEncryptionWasAskedFor(bool storeRegisteredFirst)
	{
		// The control for the arm above: without the decorator the same read finds the field, so the
		// absence asserted there is the decorator's doing and not the probe's.
		await using var provider = BuildHost(storeRegisteredFirst, static _ => { });

		var atRest = await AppendThroughTheWrittenStoreAndReadBeneathAsync(provider);

		atRest.Contains(Pii, StringComparison.Ordinal).ShouldBeTrue();
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RecordAnAppend_WhenThroughputMetricsWereAskedFor(bool storeRegisteredFirst)
	{
		await using var provider = BuildHost(storeRegisteredFirst, static services => services.AddEventStoreThroughputMetrics());
		using var appended = AppendCounter.For(provider);

		_ = await AppendThroughTheWrittenStoreAndReadBeneathAsync(provider);

		appended.Total.ShouldBe(
			1, "the host asked for throughput metrics and an append through the written store recorded nothing");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RecordNothing_WhenNoThroughputMetricsWereAskedFor(bool storeRegisteredFirst)
	{
		await using var provider = BuildHost(storeRegisteredFirst, static services => services.AddMetrics());
		using var appended = AppendCounter.For(provider);

		_ = await AppendThroughTheWrittenStoreAndReadBeneathAsync(provider);

		appended.Total.ShouldBe(0);
	}

	[Fact]
	public async Task RefuseToStart_WhenEncryptionWasAskedForBeforeAnyStoreWasRegistered()
	{
		// The one order in which there is nothing to wrap yet. It must not pass for encrypted: the store
		// registered afterwards is written through undecorated.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDataSubjectHashing();
		_ = services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = "test-pepper-0123456789abcdef0123456789ab");
		_ = services.AddEncryption(static b => b.UseInMemoryKeyManagement("test").SetAsPrimary("test"));
		_ = services.AddExcaliburEventSourcing(static events => _ = events.RegisterEventTypes<SubjectRegistered>());
		_ = services.AddEventSourcingCryptoShredding();
		_ = services.AddInMemoryEventStore();
		await using var provider = services.BuildServiceProvider();

		var check = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
			.Single(static h => h.GetType().Name == "CryptoShreddingWiringValidator");

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));
		refusal.Message.ShouldContain("not wired for at-rest field encryption");
	}

	private static ServiceProvider BuildHost(bool storeRegisteredFirst, Action<IServiceCollection> decorate)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddDataSubjectHashing();
		_ = services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = "test-pepper-0123456789abcdef0123456789ab");
		_ = services.AddEncryption(static b => b.UseInMemoryKeyManagement("test").SetAsPrimary("test"));
		_ = services.AddSingleton<IKeyManagementAdmin>(static sp =>
			(IKeyManagementAdmin)sp.GetRequiredService<IKeyManagementProvider>());

		// Per-subject encryption records the keys it mints in the erasure store, so the host has one.
		_ = services.AddInMemoryErasureStore();
		_ = services.AddNoLegalHolds();
		_ = services.AddGdprErasure(static o => o.KeyShredOnlyErasure = true);

		if (storeRegisteredFirst)
		{
			_ = services.AddInMemoryEventStore();
		}

		_ = services.AddExcaliburEventSourcing(static events => _ = events.RegisterEventTypes<SubjectRegistered>());

		if (!storeRegisteredFirst)
		{
			_ = services.AddInMemoryEventStore();
		}

		decorate(services);
		return services.BuildServiceProvider();
	}

	private static void PrimeEncryption(IServiceProvider provider)
	{
		// Resolving the providers runs their factories, which register them; a host does this at start.
		_ = provider.GetServices<IEncryptionProvider>().ToList();
		provider.GetRequiredService<IEncryptionProviderRegistry>().SetPrimary("test");
	}

	private static async Task<string> AppendThroughTheWrittenStoreAndReadBeneathAsync(IServiceProvider provider)
	{
		// The keyed "default" store is what a repository is constructed over.
		var written = provider.GetRequiredKeyedService<IEventStore>("default");
		_ = await written.AppendAsync(
			"agg-1",
			"Subject",
			[new SubjectRegistered { SubjectId = "subject-42", FullName = Pii }],
			-1,
			CancellationToken.None);

		// The concrete store beneath every decorator: what is at rest.
		var beneath = provider.GetRequiredService<InMemoryEventStore>();
		var stored = await beneath.LoadAsync("agg-1", "Subject", CancellationToken.None);
		stored.Count.ShouldBe(1);
		return Encoding.UTF8.GetString(stored[0].EventData);
	}

	/// <summary>
	/// Counts appends recorded on this host's own meters. Scoped to the host's meter factory so an append
	/// in another test, running at the same moment in this process, is not counted here.
	/// </summary>
	private sealed class AppendCounter : IDisposable
	{
		private readonly MeterListener _listener = new();
		private long _total;

		private AppendCounter(IMeterFactory factory)
		{
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Name == EventSourcingMetricNames.EventsAppended
					&& ReferenceEquals(instrument.Meter.Scope, factory))
				{
					listener.EnableMeasurementEvents(instrument);
				}
			};
			_listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
			_listener.Start();
		}

		public long Total => Interlocked.Read(ref _total);

		public static AppendCounter For(IServiceProvider provider) =>
			new(provider.GetRequiredService<IMeterFactory>());

		public void Dispose() => _listener.Dispose();
	}

	[MessageName("Test.EventStoreDecoratorsReachTheWrittenStore.SubjectRegistered")]
	private sealed record SubjectRegistered : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata { get; init; }

		[DataSubjectId]
		public string SubjectId { get; init; } = string.Empty;

		[PersonalData]
		public string? FullName { get; init; }
	}
}
