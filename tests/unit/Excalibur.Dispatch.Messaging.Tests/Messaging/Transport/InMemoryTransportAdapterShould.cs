// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Tests.Messaging.Transport;

/// <summary>
///     Tests for the <see cref="InMemoryTransportAdapter" /> class.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class InMemoryTransportAdapterShould : IAsyncDisposable
{
	private readonly InMemoryTransportAdapter _sut = new(NullLogger<InMemoryTransportAdapter>.Instance);

	[Fact]
	public void ThrowForNullLogger() =>
		Should.Throw<ArgumentNullException>(() => new InMemoryTransportAdapter(null!));

	[Fact]
	public void CreateWithDefaultOptions()
	{
		_sut.ShouldNotBeNull();
		_sut.Name.ShouldBe(InMemoryTransportAdapter.DefaultName);
		_sut.TransportType.ShouldBe(InMemoryTransportAdapter.TransportTypeName);
	}

	[Fact]
	public async Task CreateWithCustomOptions()
	{
		var adapter = new InMemoryTransportAdapter(
			NullLogger<InMemoryTransportAdapter>.Instance,
			new InMemoryTransportOptions { Name = "custom-adapter", ChannelCapacity = 500 });

		adapter.Name.ShouldBe("custom-adapter");

		await adapter.DisposeAsync().ConfigureAwait(false);
	}

	[Fact]
	public void NotBeRunningInitially()
	{
		_sut.IsRunning.ShouldBeFalse();
	}

	[Fact]
	public void HaveEmptySentMessagesInitially()
	{
		_sut.SentMessages.Count.ShouldBe(0);
	}

	[Fact]
	public async Task ThrowForNullTransportMessageOnReceive()
	{
		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.ReceiveAsync(null!, A.Fake<IDispatcher>(), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowForNullDispatcherOnReceive()
	{
		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.ReceiveAsync(new object(), null!, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task ReturnFailedResultWhenNotRunning()
	{
		var message = A.Fake<IDispatchMessage>();
		var result = await _sut.ReceiveAsync(message, A.Fake<IDispatcher>(), CancellationToken.None).ConfigureAwait(false);

		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task ReturnFailedResultForInvalidMessageType()
	{
		// Start the adapter first
		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Pass a non-IDispatchMessage object
		var result = await _sut.ReceiveAsync("not-a-message", A.Fake<IDispatcher>(), CancellationToken.None).ConfigureAwait(false);

		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task StartSuccessfully()
	{
		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);
		_sut.IsRunning.ShouldBeTrue();
	}

	[Theory]
	[InlineData(false, null)]
	[InlineData(true, "adapter.named")]
	public async Task DispatchLocallyWithoutInventingAnExternalIdentity(bool named, string? expected)
	{
		await _sut.StartAsync(CancellationToken.None);
		var dispatcher = A.Fake<IDispatcher>();
		IMessageContext? received = null;
		A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(call => received = call.Arguments.Get<IMessageContext>(1))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));
		IDispatchMessage message = named ? new NamedMessage() : new UnnamedMessage();
		(await _sut.ReceiveAsync(message, dispatcher, CancellationToken.None)).Succeeded.ShouldBeTrue();
		received.ShouldNotBeNull();
		received.GetMessageType().ShouldBe(expected);
	}

	[MessageName("adapter.named")]
	private sealed class NamedMessage : IDispatchMessage;

	private sealed class UnnamedMessage : IDispatchMessage;

	[Fact]
	public async Task StopSuccessfully()
	{
		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await _sut.StopAsync(CancellationToken.None).ConfigureAwait(false);
		_sut.IsRunning.ShouldBeFalse();
	}

	[Fact]
	public void ImplementITransportAdapter()
	{
		_sut.ShouldBeAssignableTo<ITransportAdapter>();
	}

	[Fact]
	public void ImplementITransportHealthChecker()
	{
		_sut.ShouldBeAssignableTo<ITransportHealthChecker>();
	}

	[Fact]
	public void ImplementIAsyncDisposable()
	{
		_sut.ShouldBeAssignableTo<IAsyncDisposable>();
	}

	[Fact]
	public void HaveConstantDefaultName()
	{
		InMemoryTransportAdapter.DefaultName.ShouldBe("InMemory");
	}

	[Fact]
	public void HaveConstantTransportTypeName()
	{
		InMemoryTransportAdapter.TransportTypeName.ShouldBe("inmemory");
	}

	public async ValueTask DisposeAsync() => await _sut.DisposeAsync().ConfigureAwait(false);

	/// <summary>
	/// SAFETY: the same supplied identity delivered twice is ONE message, so deduplication can see it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The three-argument receive generates a fresh identity per call, so delivering one message twice
	/// produced two unrelated <c>MessageId</c> values and anything keyed on that identity -- idempotency
	/// middleware, an inbox, a consumer's own deduplication -- saw two different messages.
	/// </para>
	/// <para>
	/// This is the worst place for that defect, which is why the arm exists. A consumer reaches for an
	/// in-memory transport precisely to prove THEIR OWN handler is idempotent; written against the
	/// three-argument call, their test delivers the same message twice, watches the handler run twice, and
	/// passes -- having deduplicated nothing. The test they wrote to protect themselves is the one test
	/// that cannot fail.
	/// </para>
	/// <para>
	/// Make the overload ignore its parameter and mint, and this arm reddens.
	/// </para>
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task CarryTheSuppliedIdentityThroughSoARedeliveryIsRecognisable()
	{
		var message = A.Fake<IDispatchMessage>();
		var dispatcher = A.Fake<IDispatcher>();
		var observed = new List<string?>();

		_ = A.CallTo(() => dispatcher.DispatchAsync(
				A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(call => observed.Add(((IMessageContext)call.Arguments[1]!).MessageId))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));

		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);

		_ = await _sut.ReceiveAsync(message, dispatcher, "delivery-1", CancellationToken.None)
			.ConfigureAwait(false);
		_ = await _sut.ReceiveAsync(message, dispatcher, "delivery-1", CancellationToken.None)
			.ConfigureAwait(false);

		observed.Count.ShouldBe(
			2,
			"control: both deliveries must have reached the dispatcher at all. One observation means the "
			+ "adapter refused a delivery, which is a different failure from the one this arm is about.");

		observed.Distinct(StringComparer.Ordinal).Count().ShouldBe(
			1,
			"two deliveries of the same message under the same supplied identity must present ONE identity. "
			+ "Minting a fresh one makes a redelivery indistinguishable from a new message, so a consumer's "
			+ "idempotency test passes against a framework that deduplicated nothing.");

		observed[0].ShouldBe(
			"delivery-1",
			"and the identity presented must be the one supplied, not merely a stable fabrication -- a "
			+ "consumer correlates it with the identity their own broker assigned.");
	}

	/// <summary>
	/// LIVENESS: two DIFFERENT supplied identities stay two messages.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by an adapter that collapses every delivery to
	/// one constant identity, which would make two genuinely distinct messages look like a redelivery and
	/// silently drop the second wherever deduplication is in play. That is the more damaging direction.
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task StillPresentTwoDistinctIdentitiesAsTwoMessages()
	{
		var message = A.Fake<IDispatchMessage>();
		var dispatcher = A.Fake<IDispatcher>();
		var observed = new List<string?>();

		_ = A.CallTo(() => dispatcher.DispatchAsync(
				A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(call => observed.Add(((IMessageContext)call.Arguments[1]!).MessageId))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));

		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);

		_ = await _sut.ReceiveAsync(message, dispatcher, "delivery-1", CancellationToken.None)
			.ConfigureAwait(false);
		_ = await _sut.ReceiveAsync(message, dispatcher, "delivery-2", CancellationToken.None)
			.ConfigureAwait(false);

		observed.Distinct(StringComparer.Ordinal).Count().ShouldBe(
			2,
			"two distinct supplied identities are two distinct messages. Collapsing them would make the "
			+ "second look like a duplicate and get dropped wherever deduplication runs.");
	}

	/// <summary>
	/// The documented fallback: omitting the identity mints one, so the three-argument path is pinned.
	/// </summary>
	/// <remarks>
	/// The remarks on the overload tell a consumer that omitting the identity generates a fresh one per
	/// call, and that this is why the three-argument receive cannot express a redelivery. That sentence is
	/// a claim about behaviour, so it is asserted here rather than left to be trusted.
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task MintAFreshIdentityWhenNoneIsSupplied()
	{
		var message = A.Fake<IDispatchMessage>();
		var dispatcher = A.Fake<IDispatcher>();
		var observed = new List<string?>();

		_ = A.CallTo(() => dispatcher.DispatchAsync(
				A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(call => observed.Add(((IMessageContext)call.Arguments[1]!).MessageId))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));

		await _sut.StartAsync(CancellationToken.None).ConfigureAwait(false);

		_ = await _sut.ReceiveAsync(message, dispatcher, CancellationToken.None).ConfigureAwait(false);
		_ = await _sut.ReceiveAsync(message, dispatcher, CancellationToken.None).ConfigureAwait(false);

		observed.Count.ShouldBe(2, "control: both deliveries reached the dispatcher.");
		observed.Distinct(StringComparer.Ordinal).Count().ShouldBe(
			2,
			"the three-argument receive generates a fresh identity per call. This is the documented behaviour "
			+ "and the reason it cannot express a redelivery -- pass an explicit identity for that.");
		observed.ShouldAllBe(id => !string.IsNullOrWhiteSpace(id), "a minted identity must not be blank.");
	}

	/// <summary>
	/// SAFETY: two processes computing one occurrence's identity must get the same answer.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Leader election is optional in this framework, so the ordinary production shape for a cron timer is
	/// several instances each running the adapter. Minting an identity per firing gave the SAME scheduled
	/// occurrence a different identity on every instance, so a job that sends a mail or charges a card ran
	/// once per instance and an idempotency filter keyed on the message identity was structurally unable
	/// to collapse them.
	/// </para>
	/// <para>
	/// The identity is asserted here rather than through a firing, because its whole value is that it is a
	/// property of the FORMULA -- two processes never share a delivery, only the name and the instant.
	/// </para>
	/// </remarks>
	[Fact]
	public void DeriveOneCronOccurrenceIdentityAcrossInstancesAndTimeZones()
	{
		var occurrence = new DateTimeOffset(2026, 11, 20, 14, 30, 0, TimeSpan.Zero);

		// The same instant expressed in another offset: a host in Chicago and a host in UTC must agree.
		var sameInstantElsewhere = occurrence.ToOffset(TimeSpan.FromHours(-6));

		CronTimerTransportAdapter.OccurrenceIdentity("nightly-invoices", sameInstantElsewhere).ShouldBe(
			CronTimerTransportAdapter.OccurrenceIdentity("nightly-invoices", occurrence),
			"two instances in different time zones fire the same occurrence, so they must compute the same "
			+ "identity. An identity that varies with the host defeats the only reason it exists.");
	}

	/// <summary>
	/// LIVENESS: two DIFFERENT occurrences, or two different timers, stay distinct.
	/// </summary>
	/// <remarks>
	/// Without this the arm above is satisfied by a constant, which would make every firing of every timer
	/// look like a redelivery of the first and get dropped wherever deduplication runs -- a scheduled job
	/// that executes once and never again. That is the more damaging direction of this fix.
	/// </remarks>
	[Fact]
	public void StillSeparateDistinctOccurrencesAndDistinctTimers()
	{
		var first = new DateTimeOffset(2026, 11, 20, 14, 30, 0, TimeSpan.Zero);
		var second = first.AddMinutes(1);

		CronTimerTransportAdapter.OccurrenceIdentity("nightly-invoices", second).ShouldNotBe(
			CronTimerTransportAdapter.OccurrenceIdentity("nightly-invoices", first),
			"two firings of one timer are two occurrences. Collapsing them would make the second look like a "
			+ "duplicate and get dropped, so the job would run once and never again.");

		CronTimerTransportAdapter.OccurrenceIdentity("hourly-digest", first).ShouldNotBe(
			CronTimerTransportAdapter.OccurrenceIdentity("nightly-invoices", first),
			"two timers that happen to fire at the same instant are not the same occurrence.");
	}
}
