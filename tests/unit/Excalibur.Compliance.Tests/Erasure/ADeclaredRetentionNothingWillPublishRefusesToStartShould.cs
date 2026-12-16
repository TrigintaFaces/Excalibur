// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A host that declares a retention into a deployment-wide record nothing will ever write to is refused
/// at startup, and every host that is merely unusual is still allowed to start.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHAT WENT WRONG WITHOUT THIS, AND IT IS NOT A RACE.</b> Declaring a retention and publishing it to
/// the deployment-wide record are two separate registrations. A host that adds erasure, adds a
/// provider's erasure store, and declares a retention — but never adds the erasure scheduler — has no
/// trigger for the publish at all. The record stays empty, and the containment predicate every
/// destruction is gated on holds TRIVIALLY, because it compares against a record holding nothing. The key
/// covering legally retained data is destroyed irreversibly and the request is attested with a signed
/// certificate. Every erasure that host performs, every time.
/// </para>
/// <para>
/// <b>THE OVER-REFUSAL ARMS ARE THE POINT OF THIS CLASS, NOT PADDING.</b> A guard on an irreversible
/// path is cheap to write and expensive to get wrong in the permissive direction — but refusing a
/// CORRECT host is its own outage, and the configurations below are legitimate. A declaration with no
/// deployment-wide record at all is the single-process shape, where there is no other instance's view to
/// be behind and nothing to be stale about; refusing it would stop a correct deployment from running for
/// a hazard it cannot have. Three of these five arms exist to pin that the guard stays silent.
/// </para>
/// <para>
/// <b>WHAT THIS DOES NOT ESTABLISH.</b> It does not make the cross-instance guarantee hold. That the
/// record holds every declaration every live instance holds is a property no instance can evaluate,
/// because none can enumerate the live instances. This closes the deployment where the record is NEVER
/// written; the interval between a new instance becoming able to serve and its own write completing stays
/// open, and no arm here speaks to it.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ADeclaredRetentionNothingWillPublishRefusesToStartShould
{
	/// <summary>
	/// SAFETY: a declared retention plus a record plus no publisher is refused.
	/// </summary>
	/// <remarks>
	/// The arm the subsystem had none of. RED before this validator existed, because nothing anywhere
	/// examined the combination. RED-detecting mutant afterwards: invert either registration probe, or
	/// return Success in place of the final Fail.
	/// </remarks>
	[Fact]
	public void RefuseADeclaredRetentionWithARecordAndNoPublisher()
	{
		var result = Validate(
			declarations: 1,
			registerLedger: true,
			registerScheduler: false);

		result.Failed.ShouldBeTrue(
			"the record would stay empty forever, so every destruction is checked against nothing and a "
			+ "key covering legally retained data is destroyed on every erasure while the certificate "
			+ "attests the request was discharged. Starting is the one outcome that cannot be right.");

		result.FailureMessage.ShouldContain(
			"AddErasureScheduler",
			Case.Sensitive,
			"the refusal must name the registration that fixes it. An operator reading this at startup "
			+ "cannot act on a message that only states the problem.");
	}

	/// <summary>
	/// LIVENESS: the same host with the publisher registered starts.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by a validator that refuses every host which
	/// declares a retention at all — which would make declaring one impossible rather than safe.
	/// </remarks>
	[Fact]
	public void AllowADeclaredRetentionWhenThePublisherIsRegistered()
	{
		Validate(declarations: 1, registerLedger: true, registerScheduler: true)
			.Succeeded.ShouldBeTrue(
				"the scheduler's poll is what writes this instance's declarations into the record, so "
				+ "this is the correctly wired multi-instance deployment and must start.");
	}

	/// <summary>
	/// LIVENESS, AND THE MOST IMPORTANT ONE: a single-process host with no record still starts.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the arm that stops the guard becoming a worse defect than the one it fixes. With no
	/// deployment-wide record there is no other instance's view to be behind, so a host declaring
	/// retentions without one is not misconfigured — it is the ordinary single-process shape, and an
	/// in-memory or deployment-local erasure store registers no record at all.
	/// </para>
	/// <para>
	/// A validator that keyed only on "declarations exist and no scheduler" would pass the safety arm
	/// above and fail here, refusing startup to a correct deployment for a hazard it cannot have.
	/// </para>
	/// </remarks>
	[Fact]
	public void AllowADeclaredRetentionWhenNoRecordIsRegisteredAtAll()
	{
		Validate(declarations: 2, registerLedger: false, registerScheduler: false)
			.Succeeded.ShouldBeTrue(
				"no deployment-wide record means no other instance can hold a view this one is behind. "
				+ "Refusing here would stop a correct single-process deployment from running.");
	}

	/// <summary>
	/// LIVENESS: a host that declared nothing is not refused.
	/// </summary>
	/// <remarks>
	/// The guard must be reachable only by hosts that actually declared a retention. A host with none has
	/// nothing a stale instance could wrongly destroy, so there is nothing to publish and nothing to
	/// refuse.
	/// </remarks>
	[Fact]
	public void AllowAHostThatDeclaredNoRetentions()
	{
		Validate(declarations: 0, registerLedger: true, registerScheduler: false)
			.Succeeded.ShouldBeTrue(
				"with no declarations the record has nothing to carry, so an empty record is the correct "
				+ "state rather than a dangerous one.");
	}

	/// <summary>
	/// A container that cannot answer the question is refused, not quietly passed.
	/// </summary>
	/// <remarks>
	/// The third outcome. "I could not determine whether the declarations will be published" is not
	/// "they will be", and on an irreversible path the difference is the whole guard: reporting success
	/// from an unanswerable probe turns NOT MEASURED into VERIFIED. RED-detecting mutant: return Success
	/// when the registration inspector is absent.
	/// </remarks>
	[Fact]
	public void RefuseAContainerThatCannotBeProbed()
	{
		// A provider that supplies no IServiceProviderIsService. Deliberately not a mock of the
		// inspector: the case under test is its ABSENCE.
		var result = new ErasureRetentionAdvanceWiringValidator(new EmptyServiceProvider())
			.Validate(name: null, Options(declarations: 1));

		result.Failed.ShouldBeTrue(
			"the probe could not run, so the question was not answered. Passing would record an "
			+ "unverified assumption as a verified one, about a destruction that cannot be undone.");
	}

	/// <summary>
	/// SAFETY: the scheduler registered and DISABLED is refused, because a disabled scheduler never polls
	/// and the poll is what advances the record.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The arm that shows registration is not the property.</b>
	/// <c>ErasureSchedulerBackgroundService.ExecuteAsync</c> returns at its first statement when
	/// <c>Enabled</c> is false, BEFORE the advance, so this host reaches the exact state the safety arm
	/// above describes — a record present, readable and empty forever — while a registration probe reports
	/// success. The guard existed, was correct about what it measured, and could not fail for this
	/// configuration. <c>Enabled</c> is public, settable and shipped, and no options validator constrains
	/// it, so the configuration is one line of a consumer's composition.
	/// </para>
	/// <para>
	/// RED-detecting mutant: drop the <c>Enabled</c> read, or compare it the other way round.
	/// </para>
	/// </remarks>
	[Fact]
	public void RefuseADeclaredRetentionWhoseSchedulerIsRegisteredButDisabled()
	{
		var result = Validate(
			declarations: 1,
			registerLedger: true,
			registerScheduler: true,
			schedulerEnabled: false);

		result.Failed.ShouldBeTrue(
			"a disabled scheduler does not poll, and the poll is the only thing that advances the record. "
			+ "This is the same end state as registering no scheduler at all, so it must have the same "
			+ "verdict -- and it is more dangerous, because the registration looks correct.");

		result.FailureMessage.ShouldContain(
			nameof(ErasureSchedulerOptions.Enabled),
			Case.Sensitive,
			"the refusal must name the flag that caused it. An operator who registered the scheduler and "
			+ "reads a message about adding the scheduler will conclude the validator is wrong.");
	}

	/// <summary>
	/// LIVENESS: the scheduler registered and explicitly ENABLED starts.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by a validator that refuses every host which
	/// registers scheduler options at all, which would make the correct configuration unreachable.
	/// </remarks>
	[Fact]
	public void AllowADeclaredRetentionWhoseSchedulerIsRegisteredAndEnabled()
	{
		Validate(
			declarations: 1,
			registerLedger: true,
			registerScheduler: true,
			schedulerEnabled: true)
			.Succeeded.ShouldBeTrue(
				"this is the configuration the refusal tells an operator to reach. If it does not start, "
				+ "the guard has no permitted state and the subsystem is unusable.");
	}

	private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(
		int declarations,
		bool registerLedger,
		bool registerScheduler,
		bool? schedulerEnabled = null)
	{
		var services = new ServiceCollection();

		// Null means the host registered no scheduler options at all, which is the shape every arm
		// written before the Enabled read used. It must keep behaving as "not disabled": the option
		// defaults to true, so an absent binding is an enabled scheduler and refusing it would refuse
		// every host that never touched the options.
		if (schedulerEnabled is { } enabled)
		{
			_ = services.Configure<ErasureSchedulerOptions>(o => o.Enabled = enabled);
		}

		// Registration is all this validator probes, so a descriptor is enough and nothing needs to be
		// constructible. That is the point of probing registration rather than resolving: a singleton
		// holding the root provider must not resolve a scoped service.
		if (registerLedger)
		{
			services.AddSingleton(
				typeof(IErasureRetentionDeclarationLedger),
				_ => throw new NotSupportedException("registration is probed, never resolved"));
		}

		if (registerScheduler)
		{
			services.AddSingleton(
				typeof(ErasureSchedulerBackgroundService),
				_ => throw new NotSupportedException("registration is probed, never resolved"));
		}

		using var provider = services.BuildServiceProvider();

		return new ErasureRetentionAdvanceWiringValidator(provider)
			.Validate(name: null, Options(declarations));
	}

	private static AggregateRetentionOptions Options(int declarations)
	{
		var options = new AggregateRetentionOptions();

		for (var i = 0; i < declarations; i++)
		{
			options.Aggregates.Add(new ErasureRetention
			{
				AggregateType = "SalesRecord" + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
				Tenant = KeyedTenantPartition.Scoped(TenantDefaults.DefaultTenantId),
				Basis = LegalHoldBasis.LegalObligation,
				Justification =
					"Sales records are kept for six years under the tax code's record-keeping requirement "
					+ "and for product-recall traceability.",
				RetentionPeriod = TimeSpan.FromDays(365 * 6),
			});
		}

		return options;
	}

	/// <summary>A provider that resolves nothing, so the registration probe itself is unavailable.</summary>
	private sealed class EmptyServiceProvider : IServiceProvider
	{
		public object? GetService(Type serviceType) => null;
	}
}
