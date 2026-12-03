// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.Dispatch.Transport.Pulsar;

/// <summary>
/// Configuration options for the Apache Pulsar transport.
/// </summary>
/// <remarks>
/// Mirrors the native configuration surface of the underlying Pulsar client (service URL, topic,
/// subscription identity and type, and receive tuning) so consumers can tune the transport without
/// reaching for a second options object.
/// </remarks>
public sealed class PulsarOptions
{
	/// <summary>
	/// Gets or sets the Pulsar broker service URL.
	/// </summary>
	/// <value>The Pulsar service URL, for example <c>pulsar://localhost:6650</c>.</value>
	[Required]
	public string ServiceUrl { get; set; } = "pulsar://localhost:6650";

	/// <summary>
	/// Gets or sets a value indicating whether an unencrypted broker URL is refused.
	/// </summary>
	/// <value>
	/// <see langword="true"/> (the default) to refuse a <see cref="ServiceUrl"/> whose scheme is not
	/// <c>pulsar+ssl</c> or <c>https</c>; <see langword="false"/> to accept a plaintext broker URL.
	/// </value>
	/// <remarks>
	/// The <c>pulsar://</c> and <c>http://</c> schemes carry the authentication token and every payload in
	/// the clear. Set this to <see langword="false"/> only for a broker reached over a channel that is
	/// already encrypted, or for local development.
	/// </remarks>
	public bool RequireTls { get; set; } = true;

	/// <summary>
	/// Gets or sets the Pulsar topic name.
	/// </summary>
	/// <value>The Pulsar topic name.</value>
	public string Topic { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets a value indicating whether a published message is also a binary-mode CloudEvent.
	/// </summary>
	/// <value>
	/// <see langword="true"/> by default. Set <see langword="false"/> to publish the plain message, which carries
	/// no CloudEvents attributes.
	/// </value>
	/// <remarks>
	/// By default every message is a CloudEvent under the house convention (ce- properties): <c>specversion</c> (<c>1.0</c>), <c>id</c> (the
	/// message id), <c>type</c> (the declared <c>[MessageName]</c>, or the CLR type's full name when none is
	/// declared), <c>source</c> (the destination) and <c>time</c>, with the serialized payload as the body and
	/// its media type as the data content type. Any consumer of that binding can type and deduplicate it.
	/// </remarks>
	public bool PublishCloudEventAttributes { get; set; } = true;

	/// <summary>
	/// Gets or sets the subscription name — the durable consumer identity shared by competing
	/// consumers (the Pulsar analog of a Kafka consumer group).
	/// </summary>
	/// <value>The subscription name.</value>
	public string SubscriptionName { get; set; } = "dispatch-subscription";

	/// <summary>
	/// Gets or sets the subscription type controlling message distribution across consumers on the
	/// subscription. Defaults to <see cref="PulsarSubscriptionType.Shared"/> (competing consumers).
	/// </summary>
	/// <value>The subscription type.</value>
	public PulsarSubscriptionType SubscriptionType { get; set; } = PulsarSubscriptionType.Shared;

	/// <summary>
	/// Gets or sets where a NEW subscription starts reading. Defaults to
	/// <see cref="PulsarSubscriptionInitialPosition.Latest" />, which is the value already in force —
	/// this makes it stated rather than inherited from the client.
	/// </summary>
	/// <remarks>
	/// Ignored by a subscription that already exists: it resumes from its own cursor. The Kafka
	/// transport expresses the same choice through its offset-reset option; declaring it here means a
	/// reader can answer "where does a new subscriber begin?" from our options rather than from a
	/// third-party library's defaults.
	/// </remarks>
	/// <value>The initial read position for a new subscription.</value>
	public PulsarSubscriptionInitialPosition SubscriptionInitialPosition { get; set; } =
		PulsarSubscriptionInitialPosition.Latest;

	/// <summary>
	/// Gets or sets the receive tuning options for batching and payload limits.
	/// </summary>
	/// <value>The receive tuning options.</value>
	public PulsarReceiveTuningOptions Receive { get; set; } = new();
}

/// <summary>
/// Receive-side tuning options for the Pulsar transport.
/// </summary>
public sealed class PulsarReceiveTuningOptions
{
	/// <summary>
	/// Gets or sets the maximum number of messages to drain per receive call. Caps the per-call batch
	/// even when the caller requests more.
	/// </summary>
	/// <value>The maximum receive batch size. Must be at least 1. Defaults to 10.</value>
	[Range(1, int.MaxValue)]
	public int MaxBatchSize { get; set; } = 10;

	/// <summary>
	/// Gets or sets the maximum accepted payload size in bytes, or <see langword="null"/> to opt
	/// out of the payload-size limit.
	/// </summary>
	/// <value>
	/// The maximum payload size in bytes, or <see langword="null"/> for no limit. Defaults to
	/// <see cref="PayloadSizeGuard.DefaultMaxPayloadBytes"/> (4 MiB), matching the other transports so the
	/// poison-message guard is active by default.
	/// </value>
	[Range(1, int.MaxValue)]
	public int? MaxPayloadBytes { get; set; } = PayloadSizeGuard.DefaultMaxPayloadBytes;

	/// <summary>
	/// Gets or sets the topic a rejected message is produced to, or <see langword="null"/> for none.
	/// </summary>
	/// <value>The dead-letter topic name, or <see langword="null"/>.</value>
	/// <remarks>
	/// The Pulsar client has no dead-letter policy, so the receiver produces the copy itself, before it
	/// acknowledges the original. With no dead-letter topic, a reject without requeue is refused: the message
	/// stays unacknowledged rather than being discarded.
	/// </remarks>
	public string? DeadLetterTopic { get; set; }
}
