// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Excalibur.Dispatch.CloudEvents;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Encodes a CloudEvent as a Kafka message, in structured mode (JSON payload) or binary mode (message headers).
/// </summary>
/// <remarks>
/// This is the outbound direction only. Consumed messages are decoded by the registered transport receiver.
/// </remarks>
public interface IKafkaCloudEventAdapter : ICloudEventEncoder<Message<string, string>>
{
}
