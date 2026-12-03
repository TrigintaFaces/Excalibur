// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Outbox;

/// <summary>
/// Configures the outbox reconciler, which stages integration messages that an append committed and a
/// save never managed to stage.
/// </summary>
public sealed class OutboxReconciliationOptions
{
	/// <summary>Gets or sets the subscription name the reconciler binds under.</summary>
	/// <value>Defaults to <c>outbox-reconciler</c>.</value>
	public string SubscriptionName { get; set; } = "outbox-reconciler";

	/// <summary>Gets or sets how many global-stream events are read per page.</summary>
	/// <value>Defaults to 256.</value>
	public int BatchSize { get; set; } = 256;

	/// <summary>Gets or sets how long the reconciler waits when it has nothing to do.</summary>
	/// <value>Defaults to 30 seconds.</value>
	public TimeSpan IdleDelay { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Gets or sets the admission window the reconciler asks for when it stages a recovered message.
	/// </summary>
	/// <remarks>
	/// Read from the reconciler's OWN clock at the moment it stages, deliberately, and never derived
	/// from the event. A deadline derived from an old event can already be expired by the time the
	/// reconciler reaches it, and an expired submission is refused -- permanently, because every retry
	/// recomputes the same expired value. A fresh window is always admissible.
	/// </remarks>
	/// <value>Defaults to one hour.</value>
	public TimeSpan AdmissionWindow { get; set; } = TimeSpan.FromHours(1);
}
