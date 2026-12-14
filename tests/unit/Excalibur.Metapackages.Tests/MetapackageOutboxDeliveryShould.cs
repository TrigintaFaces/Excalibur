// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.SqlServer;

using Microsoft.Extensions.Hosting;

namespace Excalibur.Metapackages.Tests;

/// <summary>
/// Locks what the SQL Server full-stack metapackage means when it advertises an outbox: a staged message
/// is actually DELIVERED by this host, or the host refuses to start.
/// </summary>
/// <remarks>
/// <para>
/// The defect: the entry point advertised "the complete Excalibur SQL Server stack: event sourcing,
/// outbox, ..." and registered the outbox STORE with no delivery loop. A consumer following the quickstart
/// got handlers returning success, rows landing durably in the outbox table, and nothing ever published.
/// No exception anywhere, so nothing downstream could learn: an outbox with no drain is
/// indistinguishable, from inside the host, from an outbox with nothing to send.
/// </para>
/// <para>
/// THE FIXTURE STATE IS THE WHOLE ARM, and it is why the first arm stages a message rather than asserting
/// a registration. A host with nothing staged cannot tell a working drain from an absent one — both
/// publish nothing — and asserting that a hosted service was registered tests the registration rather
/// than the delivery. So a message is staged and the arm waits for it to be published.
/// </para>
/// <para>
/// The provider store is substituted for the in-memory one, the same substitution and for the same reason
/// as the inbox sibling in this project: the store is provider infrastructure that needs a database, while
/// the subject here is the metapackage's WIRING, which does not. The connection string is syntactically
/// valid and never connected to.
/// </para>
/// <para>
/// Paired deliberately. Delivery-by-default is the safety arm; the opt-out arm asserts a host that
/// declares stage-only still STARTS and is not forced to deliver, so a fix that simply made delivery
/// mandatory would fail it.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Metapackages")]
public sealed class MetapackageOutboxDeliveryShould : UnitTestBase
{
	// Syntactically valid, never connected to: the in-memory store below serves every outbox read.
	private const string SqlServerConnectionString =
		"Server=localhost;Database=ExcaliburOutboxDeliveryTests;Trusted_Connection=True;TrustServerCertificate=True";

	private const string TestPepper = "metapackage-outbox-delivery-test-pepper-0123456789";

	/// <summary>
	/// THE ARM. A message staged under the metapackage defaults is published by this host.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// RED input: remove <c>AddOutboxHostedService()</c> from the preset. The message stays staged forever
	/// and the wait expires — which is exactly what a consumer following the quickstart experienced.
	/// </remarks>
	[Fact]
	public async Task DeliverAStagedMessageUnderTheSqlServerMetapackageDefaults()
	{
		var services = NewServices(out var recorder);
		_ = services.AddExcaliburSqlServer(OutboxOnly);

		await using var provider = BuildWithInMemoryOutbox(services);
		var staged = await StageOneAsync(provider).ConfigureAwait(true);

		await using var host = await StartHostedServicesAsync(provider).ConfigureAwait(true);

		var delivered = await recorder.WaitForAsync(staged, TimeSpan.FromSeconds(20)).ConfigureAwait(true);

		delivered.ShouldBeTrue(
			"a message staged under the metapackage defaults was never published. The entry point "
			+ "advertises a complete stack including the outbox, and it registered the store with no "
			+ "delivery loop -- so every handler returned success, the row was durable, and nothing ever "
			+ "sent it, with no error raised anywhere.");
	}

	/// <summary>
	/// LIVENESS, and the arm a fix that simply forced delivery on everybody would fail: a host that
	/// declares stage-only still starts, and nothing in this host publishes.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Serverless and scheduled hosting is first-class here — a long-running background service inside a
	/// function invocation is the wrong shape, and the framework ships <c>IOutboxProcessor</c> for it. So
	/// the opt-out has to remain reachable; what changed is that it must be SAID.
	/// </remarks>
	[Fact]
	public async Task StartWithoutDelivering_WhenTheHostDeclaresStageOnly()
	{
		var services = NewServices(out var recorder);
		_ = services.AddExcaliburSqlServer(sql =>
		{
			OutboxOnly(sql);
			sql.UseOutboxDelivery = false;
		});

		await using var provider = BuildWithInMemoryOutbox(services);
		var staged = await StageOneAsync(provider).ConfigureAwait(true);

		// Starting must SUCCEED. The refusal exists for a host that advertises delivery and cannot do it,
		// never for one that said it only stages.
		await using var host = await StartHostedServicesAsync(provider).ConfigureAwait(true);

		var delivered = await recorder.WaitForAsync(staged, TimeSpan.FromSeconds(2)).ConfigureAwait(true);

		delivered.ShouldBeFalse(
			"UseOutboxDelivery = false means this host stages only, so nothing here may publish -- "
			+ "otherwise a serverless host gets a background drain it explicitly declined.");
	}

	/// <summary>
	/// SAFETY: a host that declares it delivers and has no mechanism is refused at start-up, naming the
	/// option to set.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Drives the requirement seam directly, because the preset cannot reach this state once the
	/// declaration and the wiring are one act — which is the point of making them one act. This is the arm
	/// that would catch the wiring being removed from under the declaration later.
	/// RED input: delete the <c>throw</c> from the validator, or the <c>RequireOutboxDelivery</c> call.
	/// </remarks>
	[Fact]
	public async Task RefuseToStart_WhenDeliveryIsRequiredAndNoMechanismIsRegistered()
	{
		var services = NewServices(out _);
		_ = services.AddExcaliburSqlServer(sql =>
		{
			OutboxOnly(sql);
			sql.UseOutboxDelivery = false;
		});

		// The declaration WITHOUT the wiring -- the state the preset makes unreachable, asserted here so a
		// later change that separates them is caught.
		_ = services.RequireOutboxDelivery("outbox delivery is required but no mechanism is registered");

		await using var provider = BuildWithInMemoryOutbox(services);

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await StartHostedServicesAsync(provider).ConfigureAwait(true)).ConfigureAwait(true);

		thrown.Message.Contains("no mechanism is registered", StringComparison.Ordinal).ShouldBeTrue(
			"the refusal must carry the caller's own remedy text; a generic message would name the wrong "
			+ "entry point for whichever stack declared the requirement.");
	}

	/// <summary>
	/// LIVENESS for the refusal: with a mechanism registered the same requirement is satisfied and the host
	/// starts. Without this, a validator that refused every host would pass the arm above.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public async Task StartWhenDeliveryIsRequiredAndTheDrainIsRegistered()
	{
		var services = NewServices(out _);
		_ = services.AddExcaliburSqlServer(OutboxOnly);

		// The preset already declared and wired delivery; asserting the requirement again must change
		// nothing, because the mechanism is present.
		_ = services.RequireOutboxDelivery("outbox delivery is required but no mechanism is registered");

		await using var provider = BuildWithInMemoryOutbox(services);
		await using var host = await StartHostedServicesAsync(provider).ConfigureAwait(true);

		// Reaching here is the assertion: StartAsync ran every hosted service, the validator among them.
		provider.GetService<IOutboxStore>().ShouldNotBeNull("the preset must still register an outbox store");
	}

	// Everything except the outbox is turned off. The subject is outbox delivery, and the other subsystems
	// start hosted services that validate their own schema against a real database -- which this arm does
	// not have and does not need.
	private static void OutboxOnly(ExcaliburSqlServerOptions sql)
	{
		sql.ConnectionString = SqlServerConnectionString;
		sql.UseInbox = false;
		sql.UseSaga = false;
		sql.UseLeaderElection = false;
		sql.UseAuditLogging = false;
		sql.UseCompliance = false;
	}

	private static ServiceCollection NewServices(out DeliveryRecorder recorder)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.Configure<DataSubjectHashingOptions>(o => o.Pepper = TestPepper);

		recorder = new DeliveryRecorder();
		_ = services.AddSingleton(recorder);

		// The supported extension point the single drain loop drives when one is registered. Recording
		// what it was actually handed is what makes the first arm about DELIVERY rather than about a
		// registration being present.
		_ = services.AddSingleton<IOutboxPublisher, RecordingOutboxPublisher>();

		return services;
	}

	private static ServiceProvider BuildWithInMemoryOutbox(ServiceCollection services)
	{
		// Substitutes the provider store, which would open a real connection. Registered through the
		// in-memory package's own keyed entry and then bound last as the unkeyed IOutboxStore, so it wins
		// the resolution the drain performs -- the package's own non-keyed alias forwards to the "default"
		// key, which the SQL Server provider already holds. The wiring under test is unaffected by which
		// store answers.
		_ = services.AddInMemoryOutboxStore();
		_ = services.AddSingleton(static sp => sp.GetRequiredKeyedService<IOutboxStore>("inmemory"));

		return services.BuildServiceProvider();
	}

	private static async Task<string> StageOneAsync(ServiceProvider provider)
	{
		var store = provider.GetRequiredService<IOutboxStore>();
		var message = new OutboundMessage("test.delivery", [1, 2, 3], "dest");

		await store.StageMessageAsync(message, TestContext.Current.CancellationToken).ConfigureAwait(true);

		return message.Id;
	}

	private static async Task<HostedServiceScope> StartHostedServicesAsync(ServiceProvider provider)
	{
		var hosted = provider.GetServices<IHostedService>().ToList();
		var started = new List<IHostedService>(hosted.Count);

		foreach (var service in hosted)
		{
			await service.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
			started.Add(service);
		}

		return new HostedServiceScope(started);
	}

	private sealed class HostedServiceScope(List<IHostedService> started) : IAsyncDisposable
	{
		public async ValueTask DisposeAsync()
		{
			foreach (var service in started)
			{
				try
				{
					await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
				}
				catch (InvalidOperationException)
				{
					// Stopping a service that never fully started is not this arm's subject.
				}
			}
		}
	}

	internal sealed class DeliveryRecorder
	{
		private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);

		public void Record(string messageId)
		{
			lock (_delivered)
			{
				_ = _delivered.Add(messageId);
			}
		}

		public async Task<bool> WaitForAsync(string messageId, TimeSpan timeout)
		{
			var deadline = DateTimeOffset.UtcNow + timeout;

			while (DateTimeOffset.UtcNow < deadline)
			{
				lock (_delivered)
				{
					if (_delivered.Contains(messageId))
					{
						return true;
					}
				}

				await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
			}

			return false;
		}
	}

	// A minimal real publisher: it reads what is pending, records it, and settles it. Minimal rather than a
	// stub because the arm's claim is that a STAGED MESSAGE reached a publisher, and a stub that only
	// counted invocations would be satisfied by a drain polling an empty store.
	internal sealed class RecordingOutboxPublisher(IOutboxStore store, DeliveryRecorder recorder) : IOutboxPublisher
	{
		// Implemented from the interface directly, with no first-party base supplying anything, so the arm
		// binds the contract the drain actually calls rather than re-testing a framework publisher.
		public Task<OutboundMessage> PublishAsync(
			object message,
			string destination,
			DateTimeOffset? scheduledAt,
			CancellationToken cancellationToken) =>
			throw new NotSupportedException(
				"The drain settles already-staged messages through PublishPendingMessagesAsync. If this "
				+ "throws, the loop took a path this arm does not model and the arm needs revisiting "
				+ "rather than a silent default.");

		public Task<PublishingResult> PublishPendingMessagesAsync(CancellationToken cancellationToken) =>
			DrainAsync(cancellationToken);

		// Scheduled and retry sweeps run on the same loop. Draining on each is correct for this double and
		// keeps the arm from depending on which sweep happens to reach the message first.
		public Task<PublishingResult> PublishScheduledMessagesAsync(CancellationToken cancellationToken) =>
			DrainAsync(cancellationToken);

		public Task<PublishingResult> RetryFailedMessagesAsync(int maxRetries, CancellationToken cancellationToken) =>
			DrainAsync(cancellationToken);

		public PublisherStatistics GetStatistics() => new();

		private async Task<PublishingResult> DrainAsync(CancellationToken cancellationToken)
		{
			var pending = await store.GetUnsentMessagesAsync(50, cancellationToken).ConfigureAwait(false);
			var count = 0;

			foreach (var message in pending)
			{
				recorder.Record(message.Id);
				await store.MarkSentAsync(message.Id, cancellationToken).ConfigureAwait(false);
				count++;
			}

			return new PublishingResult { SuccessCount = count };
		}
	}
}
