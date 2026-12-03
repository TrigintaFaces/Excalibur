// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.CloudEvents;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// Encodes a CloudEvent as a RabbitMQ message, in structured mode (JSON payload) or binary mode (message headers).
/// </summary>
/// <remarks>
/// This is the outbound direction only. Consumed messages are decoded by the registered transport receiver.
/// </remarks>
public interface IRabbitMqCloudEventAdapter :
	ICloudEventEncoder<(IBasicProperties properties, ReadOnlyMemory<byte> body)>
{
}
