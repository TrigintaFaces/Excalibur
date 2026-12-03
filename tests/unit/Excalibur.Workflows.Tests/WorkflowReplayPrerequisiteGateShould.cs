// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Shouldly;

using Xunit;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// Binds the startup refusal for a workflow registration over an event store that cannot replay.
/// </summary>
/// <remarks>
/// Both arms are required and the liveness one is the easy one to omit. A gate that refuses every
/// configuration satisfies the safety arm perfectly while making workflows unusable, and nothing else in
/// the suite would notice: the three exactly-once conformance arms this gate exists to explain fail for
/// their own reasons on an incapable store, so they cannot distinguish a correct gate from a total one.
/// </remarks>
public sealed class WorkflowReplayPrerequisiteGateShould
{
	/// <summary>
	/// SAFETY: a store with no stream reader makes host start FAIL, naming the registration to fix.
	/// </summary>
	/// <returns>A task representing the asynchronous test.</returns>
	[Fact]
	public async Task Fail_Host_Start_When_The_Selected_Store_Cannot_Replay()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddWorkflows();
		_ = services.AddSingleton<IEventStore>(new StoreWithoutStreamReader());

		await using var provider = services.BuildServiceProvider();

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await StartAllHostedServicesAsync(provider).ConfigureAwait(false));

		// The message is the deliverable, not a detail. A consumer reading it must learn WHAT is missing
		// and WHICH registration supplies it; the previous behaviour named only an interface, and did so
		// from inside the first workflow rather than at start.
		thrown.Message.ShouldContain(nameof(IEventStoreStreamReader));
		thrown.Message.ShouldContain("UseSqlServer");
	}

	/// <summary>
	/// LIVENESS: the same registration over a replay-capable store is NOT refused by this gate.
	/// </summary>
	/// <returns>A task representing the asynchronous test.</returns>
	[Fact]
	public async Task Start_Cleanly_When_The_Selected_Store_Can_Replay()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddWorkflows();
		_ = services.AddSingleton<IEventStore>(new StoreWithStreamReader());

		await using var provider = services.BuildServiceProvider();

		// Asserted as "this gate does not fire" rather than "nothing throws at all": other startup
		// validators run in the same loop, so a bare does-not-throw would pass for reasons unrelated to
		// the property under test and would keep passing if this gate were deleted.
		var validator = provider.GetServices<IStartupPrerequisiteValidator>()
			.OfType<WorkflowReplayPrerequisiteValidator>()
			.ShouldHaveSingleItem();

		Should.NotThrow(validator.Validate);
	}

	/// <summary>
	/// LIVENESS: with no event store registered at all, this gate stays SILENT.
	/// </summary>
	/// <returns>A task representing the asynchronous test.</returns>
	/// <remarks>
	/// Event sourcing owns the absent-store refusal. If this gate also fired, a consumer who simply has
	/// not registered a store would be told to fix two unrelated things, and the one real cause would be
	/// the less prominent of the two messages.
	/// </remarks>
	[Fact]
	public void Stay_Silent_When_No_Event_Store_Is_Registered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddWorkflows();

		using var provider = services.BuildServiceProvider();

		var validator = provider.GetServices<IStartupPrerequisiteValidator>()
			.OfType<WorkflowReplayPrerequisiteValidator>()
			.ShouldHaveSingleItem();

		Should.NotThrow(validator.Validate);
	}

	/// <summary>
	/// SAFETY, and the arm the first version of this gate could not have passed: a host whose KEYED
	/// "default" store CAN replay while the NON-KEYED store cannot must still be refused.
	/// </summary>
	/// <remarks>
	/// WorkflowExecutor's constructor takes the non-keyed IEventStore, so that is the store whose
	/// capability decides whether workflows can run. The first version of this validator probed the keyed
	/// "default" store and would have cleared this host — and its arms registered the keyed store too, so
	/// they encoded the same mistake and passed while checking something the executor never uses. This arm
	/// exists so that confusion cannot return silently.
	/// </remarks>
	/// <returns>A task representing the asynchronous test.</returns>
	[Fact]
	public async Task Refuse_When_Only_The_Keyed_Store_Can_Replay()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddWorkflows();
		_ = services.AddKeyedSingleton<IEventStore>("default", new StoreWithStreamReader());
		_ = services.AddSingleton<IEventStore>(new StoreWithoutStreamReader());

		await using var provider = services.BuildServiceProvider();

		_ = await Should.ThrowAsync<InvalidOperationException>(
			async () => await StartAllHostedServicesAsync(provider).ConfigureAwait(false));
	}

	private static async Task StartAllHostedServicesAsync(IServiceProvider provider)
	{
		foreach (var hostedService in provider.GetServices<IHostedService>())
		{
			await hostedService.StartAsync(CancellationToken.None).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// A store whose only meaningful member is the capability probe, which is the only member the gate
	/// calls. The event operations throw rather than returning empty: a silent no-op here would let a
	/// future gate that accidentally reads events pass for the wrong reason.
	/// </summary>
	private abstract class CapabilityOnlyStore : IEventStore
	{
		public abstract object? GetService(Type serviceType);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			throw new NotSupportedException("The replay gate must not read events.");

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			throw new NotSupportedException("The replay gate must not read events.");

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events,
			long expectedVersion, CancellationToken cancellationToken) =>
			throw new NotSupportedException("The replay gate must not append events.");
	}

	/// <summary>Declines the stream-reader capability, as the document providers do.</summary>
	private sealed class StoreWithoutStreamReader : CapabilityOnlyStore
	{
		public override object? GetService(Type serviceType) => null;
	}

	/// <summary>Supplies the stream reader, as the relational and in-memory providers do.</summary>
	private sealed class StoreWithStreamReader : CapabilityOnlyStore
	{
		public override object? GetService(Type serviceType) =>
			serviceType == typeof(IEventStoreStreamReader) ? new FakeStreamReader() : null;

		private sealed class FakeStreamReader : IEventStoreStreamReader
		{
			public ValueTask<long> GetHeadAsync(
				KeyedTenantPartition tenant, string aggregateId, string aggregateType,
				CancellationToken cancellationToken) => ValueTask.FromResult(0L);

			public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(
				KeyedTenantPartition tenant, string aggregateId, string aggregateType,
				long afterVersion, int maxCount, CancellationToken cancellationToken) =>
				ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
		}
	}
}
