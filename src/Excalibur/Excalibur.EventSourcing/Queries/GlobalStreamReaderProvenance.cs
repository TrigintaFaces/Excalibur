// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Queries;

/// <summary>
/// Records which event-store provider contributed the registered global-stream reader, so a host that
/// configured two providers can be refused at startup instead of silently reading the wrong store.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists, and why presence of a reader was not enough.</b> Every provider registers
/// <see cref="IGlobalStreamQuery"/> with <c>TryAddSingleton</c>, so the FIRST registration wins and every
/// later one is a silent no-op. A host that calls two providers' registrations in one container resolves a
/// reader belonging to whichever ran first, and nothing says so.
/// </para>
/// <para>
/// <b>The harm is total and it reports healthy.</b> If the surviving reader is the in-memory one while
/// events are written to a relational store, it reads an empty stream: the projection host processes
/// nothing, the lag read model computes head zero with no checkpoints and truthfully reports a measured
/// lag of nothing, and a dashboard renders that as all-clear. The system delivers no projections while
/// every signal it emits says it is fine. By the rigor ladder's discriminator -- SILENCE, not severity --
/// that is the catastrophic class.
/// </para>
/// <para>
/// <b>Two startup validators already touched this seam and neither could see it.</b> Both asked whether an
/// <see cref="IGlobalStreamQuery"/> is registered. A displacement satisfies that: there IS one, it is
/// simply the wrong one. Presence as a proxy for wiring is exactly the substitution this framework's own
/// rules name, and it arrived here in the validator written for the adjacent problem.
/// </para>
/// <para>
/// <b>Registered with <c>AddSingleton</c>, never <c>TryAdd</c>, and that is the mechanism.</b> Duplicates
/// must ACCUMULATE so a second provider is countable. A provider using <c>TryAdd</c> here would reproduce
/// the defect inside its own detector.
/// </para>
/// <para>
/// <b>This does not make TryAdd wrong generally.</b> It is correct for a service a consumer may
/// legitimately override, which is why the readers use it. It is wrong for a seam carrying a guarantee,
/// because a displacement there is undetectable -- which is the distinction this type draws rather than
/// erases.
/// </para>
/// <para>
/// <b>Internal, not public, and that is deliberate.</b> Every provider assembly is already a friend of
/// this one, so no consumer-facing surface is needed -- and a public declaration would invite a consumer
/// to register one by hand, which is a truthful-looking attestation with no reader behind it. The only
/// callers are the five provider registrations, at the same seam that registers the reader.
/// </para>
/// </remarks>
/// <param name="ProviderName">
/// The provider that contributed the reader, for the refusal message. Not used for comparison: the count
/// is what decides, so a provider registering twice under one name is still a misconfiguration.
/// </param>
internal sealed record GlobalStreamReaderProvenance(string ProviderName);

/// <summary>
/// Registration for <see cref="GlobalStreamReaderProvenance"/>.
/// </summary>
internal static class GlobalStreamReaderProvenanceExtensions
{
	/// <summary>
	/// Declares that this provider contributed the global-stream reader.
	/// </summary>
	/// <param name="services">The service collection being configured.</param>
	/// <param name="providerName">
	/// The provider's name as a consumer would recognise it in their own registration call -- for example
	/// <c>UseSqlServer</c> or <c>UseInMemory</c> -- so a refusal names what they wrote rather than an
	/// internal type.
	/// </param>
	/// <returns>The same collection, for chaining.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="providerName"/> is blank.</exception>
	/// <remarks>
	/// Called at the SAME seam that registers the reader, so the declaration cannot drift from the thing it
	/// attests. <c>AddSingleton</c> rather than <c>TryAdd</c> is deliberate -- see the type's remarks.
	/// </remarks>
	internal static IServiceCollection DeclareGlobalStreamReader(
		this IServiceCollection services, string providerName)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

		return services.AddSingleton(new GlobalStreamReaderProvenance(providerName));
	}
}
