// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Locks the reverse projection check: a store registered for a type nothing folds is detected.
/// </summary>
/// <remarks>
/// <para>
/// Every other projection validator asks, for each REGISTERED projection, whether it has a store. Those
/// checks enumerate probes, and the probes are created inside the projection registration itself -- so a
/// type with a store, a configuration declaring a mode and a full set of handlers, that was never
/// registered as a projection, produced no probe and was invisible to all of them.
/// </para>
/// <para>
/// Measured in a real deployment: two read models each had a store, a configuration, a handler, a
/// repository, queries and a controller, and neither was registered as a projection. Nothing logged and
/// nothing refused. The read side worked perfectly against an index no fold ever wrote, so the screens
/// were permanently empty of anything newer than the index -- indistinguishable from "no data yet",
/// which is what makes this the silent class. It was found by a by-hand audit, which is not a control.
/// </para>
/// <para>
/// These arms drive the comparison directly against a hand-built collection rather than through a host,
/// because the property is a property of the comparison. The set that matters is reachable without
/// starting anything.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class UnregisteredProjectionValidatorShould
{
	/// <summary>
	/// SAFETY: a store for a type with no projection registration is reported.
	/// </summary>
	/// <remarks>
	/// The mutation that reddens this: drop the <c>ExceptWith</c> so the registered set is never
	/// subtracted, or key the store scan on something other than the closed generic's type argument.
	/// </remarks>
	[Fact]
	public void DetectAHandlerWhoseProjectionIsRegisteredAsNone()
	{
		var services = new ServiceCollection();

		// A handler, exactly as a consumer registers one.
		services.AddSingleton<IProjectionEventHandler<UnfoldedReadModel, SomethingHappened>,
			UnfoldedHandler>();

		var unfolded = UnregisteredProjectionValidator.FindStoresWithNoProjectionRegistration(services);

		unfolded.ShouldContain(
			nameof(UnfoldedReadModel),
			"a handler whose projection was never registered is driven by nobody. The read "
			+ "side works against a store no fold ever writes, which reads to a consumer as having no "
			+ "data yet rather than as a misconfiguration.");
	}

	/// <summary>
	/// LIVENESS: a store WITH a projection registration is not reported.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by a check that reports every projection store
	/// in the container, which would refuse every correctly-configured application at startup. That is
	/// the more damaging direction by far: the safety arm catches a silent defect, and a false positive
	/// here is a host that will not boot.
	/// </remarks>
	[Fact]
	public void StillAcceptAHandlerWhoseProjectionIsRegistered()
	{
		var services = new ServiceCollection();

		services.AddSingleton<IProjectionEventHandler<FoldedReadModel, SomethingHappened>,
			FoldedHandler>();

		// The registration probe, carrying a concrete instance exactly as the projection registration
		// does. This is the signal whose absence the safety arm detects.
		services.AddSingleton<IProjectionStoreProbe>(
			new ProjectionStoreProbe<FoldedReadModel>(ProjectionMode.Async));

		var unfolded = UnregisteredProjectionValidator.FindStoresWithNoProjectionRegistration(services);

		unfolded.ShouldNotContain(
			nameof(FoldedReadModel),
			"a correctly registered projection must not be reported. Reporting it would refuse every "
			+ "correctly-configured host at startup, which is worse than the silent defect this check "
			+ "exists to catch.");
	}

	/// <summary>
	/// LIVENESS: an empty container reports nothing, so the check cannot fire on a host without projections.
	/// </summary>
	/// <remarks>
	/// A consumer who uses event sourcing and no projections at all must be unaffected. This validator is
	/// registered from the event-sourcing registration rather than from the projection registration, so
	/// it runs on those hosts too and must stay silent there.
	/// </remarks>
	[Fact]
	public void ReportNothingWhenNoProjectionHandlerIsRegisteredAtAll()
	{
		var services = new ServiceCollection();
		services.AddSingleton<object>(new object());

		UnregisteredProjectionValidator.FindStoresWithNoProjectionRegistration(services).ShouldBeEmpty(
			"a host that registers no projection handler has nothing to report. This check runs wherever "
			+ "event sourcing is registered, so firing here would break hosts that use no projections.");
	}

	/// <summary>
	/// The refusal names the type, because a message that does not is unactionable.
	/// </summary>
	/// <remarks>
	/// The remedy is one registration line, and the consumer cannot find which line without the type
	/// name. The original defect surfaced as an empty screen with no diagnostic at all; a refusal that
	/// said only "a projection is unregistered" would be a smaller version of the same problem.
	/// </remarks>
	[Fact]
	public void NameTheOffendingTypeInTheRefusal()
	{
		var services = new ServiceCollection();
		services.AddSingleton<IProjectionEventHandler<UnfoldedReadModel, SomethingHappened>,
			UnfoldedHandler>();

		var error = Should.Throw<InvalidOperationException>(
			() => new UnregisteredProjectionValidator(services).Validate());

		error.Message.ShouldContain(
			nameof(UnfoldedReadModel),
			Case.Sensitive,
			"the refusal must name the type. The remedy is one registration line and the consumer cannot "
			+ "find it otherwise.");
	}

	/// <summary>
	/// LIVENESS: a hand-written read model -- a STORE with no handler -- is left alone.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This arm exists because the first version of this check was keyed on the STORE and would have
	/// refused this composition. <c>IProjectionStore&lt;T&gt;</c> is a public read-model store: a consumer
	/// may resolve it and write to it by hand with no fold involved, and one of this repository's own
	/// samples does precisely that -- it registers the store, then upserts into it from its own code.
	/// </para>
	/// <para>
	/// Refusing that host would have been a false positive that stops a correct application from
	/// booting, which is a worse outcome than the silent defect the check is chasing. A handler has no
	/// such second reading, which is why the discriminator is the handler.
	/// </para>
	/// </remarks>
	[Fact]
	public void StillAcceptAStoreThatTheConsumerWritesByHandWithNoHandler()
	{
		var services = new ServiceCollection();

		// A store and NO handler: the consumer maintains this read model themselves.
		services.AddSingleton<IProjectionStore<UnfoldedReadModel>>(
			_ => throw new NotSupportedException("never resolved by this arm"));

		UnregisteredProjectionValidator.FindStoresWithNoProjectionRegistration(services).ShouldBeEmpty(
			"a projection store with no handler is a read model the consumer writes themselves, which is a "
			+ "supported pattern one of our own samples uses. Refusing it would stop a correct host from "
			+ "booting -- worse than the silent defect this check exists to catch.");
	}

	private sealed class UnfoldedReadModel
	{
		public string Id { get; set; } = string.Empty;
	}

	// [MessageName] IS REQUIRED, and a startup gate in this repository enforces it: an event is stored
	// under the name it declares, so an undeclared one would fail inside the append rather than at
	// startup. Without it this fixture broke five unrelated tests in this assembly, because that gate
	// sees every IDomainEvent in the assembly and not just the ones a given test registers.
	[MessageName("test.unregistered-projection.something-happened")]
	private sealed record SomethingHappened : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata { get; init; }
	}

	private sealed class UnfoldedHandler : IProjectionEventHandler<UnfoldedReadModel, SomethingHappened>
	{
		public Task HandleAsync(
			UnfoldedReadModel projection,
			SomethingHappened domainEvent,
			ProjectionHandlerContext context,
			CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class FoldedHandler : IProjectionEventHandler<FoldedReadModel, SomethingHappened>
	{
		public Task HandleAsync(
			FoldedReadModel projection,
			SomethingHappened domainEvent,
			ProjectionHandlerContext context,
			CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class FoldedReadModel
	{
		public string Id { get; set; } = string.Empty;
	}
}
