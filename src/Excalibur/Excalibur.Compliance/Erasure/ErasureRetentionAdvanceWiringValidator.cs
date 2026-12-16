// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Erasure;

/// <summary>
/// Refuses to start a host that declares a retention into a deployment-wide record nothing will ever
/// write to.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHAT THIS PREVENTS, AND IT IS NOT A RACE.</b> Declaring a retention and advancing the
/// deployment-wide record are two separate registrations. A host that calls <c>AddGdprErasure</c>, adds
/// a provider's erasure store, and declares a retention — but never adds the erasure scheduler — has no
/// trigger for the advance at all. The record then stays EMPTY, and the containment predicate every
/// destruction is gated on holds TRIVIALLY, because it compares against a record that holds nothing. A
/// key covering legally retained data is destroyed irreversibly at the key manager and the request is
/// attested with a signed certificate. There is no window to narrow: it happens on every erasure that
/// host performs, every time, and nothing downstream can learn of it.
/// </para>
/// <para>
/// <b>THIS CLOSES THAT CASE AND IT IS NOT THE WHOLE FIX. Do not read it as one.</b> It makes the
/// never-advanced deployment unable to start. It does NOT establish that the record holds every
/// declaration every live instance holds — that is a property no instance can evaluate, because no
/// instance can enumerate the live instances, and the interval between a new instance becoming able to
/// serve and its own write completing stays open. See the compliance subsystem's architecture notes for
/// what is and is not guaranteed; the remaining obligation is a deploy-ordering one and this validator
/// cannot discharge it.
/// </para>
/// <para>
/// <b>WHY A DECLARATION WITH NO RECORD AT ALL IS ALLOWED TO START.</b> When no deployment-wide record is
/// registered, the predicate is not weakened — there is simply no other instance's view to be behind, and
/// a single-process deployment has nothing to be stale about. That configuration is legitimate and
/// refusing it would stop a correct host from running. The hazard is specifically a record that EXISTS
/// and is never written to: present, readable, empty forever, and therefore reassuring.
/// </para>
/// <para>
/// <b>The probe is sound because the advance has exactly one possible trigger.</b> The latch that writes
/// the record is internal to this assembly and is invoked from one place, the scheduler's poll, so a
/// consumer cannot supply an advance of their own and no host can be refused for advancing by some other
/// route. If that ever stops being true, this check becomes over-strict and must change with it.
/// </para>
/// <para>
/// It inspects service <em>registration</em> and never resolves what it probes: this validator is a
/// singleton holding the root provider, where resolving a scoped service would throw or root a captive.
/// Probing registration constructs nothing, uses no reflection, and returns the same verdict under
/// either scope-validation setting — so it costs a host nothing at run time and nothing at startup
/// beyond two dictionary lookups.
/// </para>
/// <para>
/// <b>REGISTRATION ALONE IS NOT THE PROPERTY, and reading it alone made this check unable to fail for
/// the configuration it exists to refuse.</b> The scheduler's <c>ExecuteAsync</c> returns at its first
/// statement when <see cref="ErasureSchedulerOptions.Enabled"/> is false, before the advance runs, so a
/// host that registers the scheduler and disables it reaches exactly the state described above —
/// a record present, readable and empty forever — while a registration probe reports success. The
/// effective check therefore reads that flag as well. Options are singletons, so this resolves no
/// scoped service and roots no captive; the constraint in the paragraph above is about not resolving the
/// probed service, not about reading configuration.
/// </para>
/// </remarks>
internal sealed class ErasureRetentionAdvanceWiringValidator : IValidateOptions<AggregateRetentionOptions>
{
	private readonly IServiceProvider _services;

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasureRetentionAdvanceWiringValidator"/> class.
	/// </summary>
	/// <param name="services"> The root service provider, used to probe registration. </param>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="services"/> is null. </exception>
	public ErasureRetentionAdvanceWiringValidator(IServiceProvider services) =>
		_services = services ?? throw new ArgumentNullException(nameof(services));

	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, AggregateRetentionOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		// A host that declared nothing has nothing a stale instance could destroy, so there is nothing
		// for the record to carry and nothing to refuse.
		if (options.Aggregates.Count == 0)
		{
			return ValidateOptionsResult.Success;
		}

		var isService = _services.GetService<IServiceProviderIsService>();

		if (isService is null)
		{
			// The question was NOT ANSWERED. Reporting success here would turn "not measured" into
			// "verified", which is the shape this guard exists to prevent -- and the thing being
			// guarded is irreversible.
			return ValidateOptionsResult.Fail(
				"Erasure could not verify that this deployment's retention declarations will reach the "
				+ "deployment-wide record, because this container does not supply "
				+ "IServiceProviderIsService. It will not start rather than assume they will: a "
				+ "declaration that never reaches the record cannot stop another instance destroying the "
				+ "key that covers the retained data.");
		}

		// No deployment-wide record means no other instance's view to be behind. A single-process
		// deployment is the normal shape here and it is not a misconfiguration.
		if (!isService.IsService(typeof(IErasureRetentionDeclarationLedger)))
		{
			return ValidateOptionsResult.Success;
		}

		// The scheduler's poll is the only thing that advances the record -- but only while the scheduler
		// actually polls. REGISTRATION IS NOT THE PROPERTY: ErasureSchedulerBackgroundService.ExecuteAsync
		// returns at its first statement when Enabled is false, before the advance, so a registered-and-
		// disabled scheduler satisfies a registration probe and publishes nothing. That is the exact state
		// this validator's own failure message describes, reached by a configuration it used to pass.
		//
		// Reading the options here does not breach the no-resolve constraint stated above, which is about
		// not resolving the probed SERVICE: IOptions<T> is a singleton, so this roots no captive and
		// throws under neither scope-validation setting.
		if (isService.IsService(typeof(ErasureSchedulerBackgroundService)))
		{
			var scheduler = _services.GetService<IOptions<ErasureSchedulerOptions>>();
			if (scheduler?.Value.Enabled != false)
			{
				return ValidateOptionsResult.Success;
			}

			return ValidateOptionsResult.Fail(
				"This host declares "
				+ options.Aggregates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
				+ " aggregate retention(s) and registers a deployment-wide retention record, and the "
				+ "erasure scheduler is registered but DISABLED ("
				+ nameof(ErasureSchedulerOptions) + "." + nameof(ErasureSchedulerOptions.Enabled)
				+ " is false), so nothing will ever write this instance's declarations into that record. "
				+ "The record stays empty and every destruction is checked against nothing. A key "
				+ "covering data this deployment is legally obliged to keep would be destroyed "
				+ "irreversibly, on every erasure, while the erasure record attests the request was "
				+ "discharged. The scheduler's poll is what advances the record, and a disabled scheduler "
				+ "does not poll. Either enable it, or do not declare retentions against a shared record: "
				+ "use a deployment-local erasure store that registers no record, where there is no other "
				+ "instance to be stale against.");
		}

		return ValidateOptionsResult.Fail(
			"This host declares "
			+ options.Aggregates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
			+ " aggregate retention(s) and registers a deployment-wide retention record, but nothing "
			+ "will ever write this instance's declarations into that record, so the record stays empty "
			+ "and every destruction is checked against nothing. A key covering data this deployment is "
			+ "legally obliged to keep would be destroyed irreversibly, on every erasure, while the "
			+ "erasure record attests the request was discharged. Add the erasure scheduler "
			+ "(AddErasureScheduler), which is what advances the record. If this deployment triggers "
			+ "erasure manually or from a serverless function and runs no scheduler, it must not also "
			+ "declare retentions against a shared record: either run the scheduler so the declarations "
			+ "are published, or use a deployment-local erasure store that registers no record, where "
			+ "there is no other instance to be stale against.");
	}
}
