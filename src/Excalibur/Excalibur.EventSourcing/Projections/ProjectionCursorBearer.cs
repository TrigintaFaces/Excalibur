// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Marks that this host registered the PULL projection processor, so it can drive projections itself.
/// </summary>
/// <remarks>
/// <para>
/// <b>Emitted by <c>AddProjectionProcessor</c> and by nothing else.</b> That is the whole design: the
/// marker and the wiring it attests are one act, so a host cannot carry a truthful-looking marker it did
/// not earn, and the three bearer states below cannot be faked apart.
/// </para>
/// <para>
/// <b>Why a marker rather than a registration-time decision.</b> Registration order is the consumer's to
/// choose: <c>AddProjection&lt;T&gt;(p =&gt; p.Inline())</c> may run before or after the host-level call, so
/// neither can see the other while it executes. Both markers are read once at StartAsync, where the whole
/// collection is known, which makes the decision order-independent by construction instead of by a
/// convention nobody can enforce.
/// </para>
/// </remarks>
internal sealed class PullProjectionProcessorRegistered;

/// <summary>
/// Marks that this host registered a BACKGROUND projection cursor and intends to drive the subscription
/// on a timer.
/// </summary>
/// <remarks>
/// Emitted by <c>EnableProjectionProcessing</c> and by nothing else. Because that method also calls
/// <c>AddProjectionProcessor</c>, a host that enables background processing carries BOTH markers, which
/// is the state that keeps the cursor running.
/// </remarks>
internal sealed class BackgroundProjectionCursorRegistered;

/// <summary>
/// Decides which process bears the obligation to advance an inline projection cursor.
/// </summary>
/// <remarks>
/// <para>
/// <b>THE INVARIANT.</b> Every composition that registers an inline projection names exactly one bearer
/// of the cursor obligation, and the bearer is decided from state the composition root can see. Three
/// bearers exist — a background driver, the consumer's own <c>ProcessPendingAsync</c> call, or (where
/// neither was chosen) the background driver again as the default. The set of compositions with no
/// bearer must be EMPTY BY CONSTRUCTION, never by documentation.
/// </para>
/// <para>
/// <b>Why the third state is a default and not a refusal.</b> Registering an inline projection without
/// either host-level call is a published, supported composition — the inline quick start says in prose
/// that neither entry point is needed, and nothing on that path requires a subscription scope, because
/// a blank one falls back to the provider's own inline identity. Refusing it would break working
/// consumers for a decision they were told they did not have to make. So "neither called" keeps the
/// cursor, which is what those consumers already have.
/// </para>
/// <para>
/// <b>What a consumer who opts out is taking on.</b> Standing the cursor down means a fold a save could
/// not finish — a crash, a cancellation, an expired wait, or a suppressed bulk load whose final
/// <c>ProcessPendingAsync</c> never happened — is recovered by the NEXT save in that process and by
/// nothing else. If saves stop, the read model stops where the last one left it. That is the existing
/// contract of the pull processor, now applied to the inline cursor as well; it is correct for a host
/// that drives projections itself and wrong for one that merely forgot.
/// </para>
/// </remarks>
internal static class ProjectionCursorBearer
{
	/// <summary>
	/// Whether an inline background cursor in this host should stand down rather than start.
	/// </summary>
	/// <param name="services">The started host's service provider.</param>
	/// <returns>
	/// <see langword="true"/> when this host registered the pull processor and did NOT register a
	/// background cursor; otherwise <see langword="false"/>.
	/// </returns>
	/// <remarks>
	/// The conjunction is the load-bearing part and both halves are required. Standing down on the pull
	/// marker ALONE would stand down every host, because <c>EnableProjectionProcessing</c> registers the
	/// pull processor too. Standing down on the absence of the background marker alone would stand down
	/// the untouched default composition, which is exactly the consumer this must not break.
	/// </remarks>
	internal static bool ShouldStandDown(IServiceProvider services)
	{
		ArgumentNullException.ThrowIfNull(services);

		return services.GetService(typeof(PullProjectionProcessorRegistered)) is not null
			&& services.GetService(typeof(BackgroundProjectionCursorRegistered)) is null;
	}
}
