// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// Options for retrying the first connection to the broker, which the transport opens while the host starts.
/// </summary>
/// <remarks>
/// <para>
/// These are named options, keyed by the transport name. Set them with
/// <see cref="IRabbitMQConnectionBuilder.ConnectRetry"/> on the transport builder, or with
/// <c>services.Configure&lt;RabbitMQConnectRetryOptions&gt;(transportName, ...)</c>.
/// </para>
/// <para>
/// Only a broker that cannot be reached is retried: a refused or failed socket, or the client reporting that
/// no endpoint was reachable. A rejected login, a failed TLS handshake and an invalid configuration fail on
/// the first attempt. Once a connection has been established,
/// <see cref="RabbitMQConnectionOptions.AutomaticRecoveryEnabled"/> governs reconnection instead.
/// </para>
/// </remarks>
public sealed class RabbitMQConnectRetryOptions
{
	/// <summary>
	/// Gets or sets how many times the first connection is retried after the first attempt.
	/// </summary>
	/// <value>
	/// The maximum number of retries. Default is 5. Set it to 0 to make a single attempt and fail
	/// immediately. Must not be negative.
	/// </value>
	public int MaxRetryCount { get; set; } = 5;

	/// <summary>
	/// Gets or sets the wait before the first retry. Each later wait doubles, up to 30 seconds.
	/// </summary>
	/// <value>The initial retry delay. Default is 1 second. Must be greater than zero.</value>
	public TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(1);
}
