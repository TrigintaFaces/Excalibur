// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// A positioned projection write lost a race: the store advanced past the position this fold was
/// computed from, and is still behind the position the fold tried to reach.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is a designed outcome, not a fault, and the distinction is the reason the type exists.</b>
/// The caller still must not treat the write as done -- the events are in neither the projection nor
/// the store's position -- so this is thrown rather than returned, and the checkpoint is left
/// unadvanced so the batch is redelivered and the fold recomputed from the current state. What it is
/// NOT is evidence that anything is broken: no data is lost, no operator action resolves it, and it
/// clears itself on the next delivery.
/// </para>
/// <para>
/// Before this type existed the same condition threw a bare <see cref="InvalidOperationException"/>
/// into a catch that could not tell it from a genuine fault, so routine contention between two hosts
/// was reported at error level with a stack trace, counted on the projection error metric, and
/// recorded against projection health. A consumer running more than one projection host -- a
/// supported deployment -- therefore saw a permanently degraded health signal for a system that was
/// working exactly as specified. The outcome set had no way to say "lost a race, retrying", so it
/// borrowed the only word it had, which was "broken".
/// </para>
/// <para>
/// Contention at a low rate is normal when more than one host drives the same subscription. Contention
/// at a sustained high rate means more hosts are driving the cursor than the deployment intends: see
/// <c>EnableProjectionProcessing</c> versus <c>AddProjectionProcessor</c>, which decide whether a host
/// runs a background cursor at all.
/// </para>
/// </remarks>
/// <param name="message">A message describing the refusal, the attempted position and the stored one.</param>
internal sealed class ProjectionContentionException(string message) : InvalidOperationException(message);
