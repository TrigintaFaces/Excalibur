// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// How an inbound endpoint is consumed: concurrency, the retry policy, and the tenancy of its messages.
/// Named per transport; the name is the transport name passed to <c>AddTransportInboundPump</c>.
/// </summary>
public sealed class TransportConsumerOptions
{
	/// <summary>
	/// Gets or sets the most messages handled at once. Messages sharing an ordering key are handled one at a
	/// time, in broker order, whatever this value is. At one, dispatch and settlement follow this pump's
	/// admission order even without an ordering key; unrelated payload preparation may still overlap.
	/// Redelivery after failure does not preserve the original order.
	/// </summary>
	/// <value>The concurrency limit. Defaults to 1.</value>
	public int MaxConcurrentMessages { get; set; } = 1;

	/// <summary>
	/// Gets or sets the delivery attempt at which a failing message is dead-lettered instead of requeued.
	/// </summary>
	/// <value>The attempt limit. Defaults to 5.</value>
	public int MaxDeliveryAttempts { get; set; } = 5;

	/// <summary>
	/// Gets or sets a value indicating whether a received message that no handler is registered for is
	/// acknowledged and logged instead of dead-lettered.
	/// </summary>
	/// <value>
	/// <see langword="false"/> (the default) to dead-letter it; <see langword="true"/> for an endpoint that
	/// legitimately receives message types it does not handle, such as a subscription to a shared topic.
	/// </value>
	public bool AcknowledgeUnhandledMessages { get; set; }

	/// <summary>
	/// Gets or sets the combined time budget for preparing and processing one delivery before its token
	/// is cancelled. Preparation includes envelope admission and deferred restoration. Waiting for a
	/// processing-concurrency permit or an earlier admission's turn does not consume this budget;
	/// processing resumes with the remainder.
	/// </summary>
	/// <value>The processing timeout. Defaults to five minutes.</value>
	public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets or sets how the tenant of a received message is decided.
	/// </summary>
	/// <value>The tenancy mode. Defaults to <see cref="EndpointTenancy.Single"/>.</value>
	public EndpointTenancy Tenancy { get; set; } = EndpointTenancy.Single;

	/// <summary>
	/// Gets or sets the endpoint's tenant when <see cref="Tenancy"/> is <see cref="EndpointTenancy.PerEndpoint"/>.
	/// </summary>
	/// <value>The tenant identifier, or <see langword="null"/>.</value>
	public string? TenantId { get; set; }
}
