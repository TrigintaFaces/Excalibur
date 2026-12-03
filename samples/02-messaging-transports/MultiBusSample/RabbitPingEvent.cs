// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace MultiBusSample;

/// <summary>
/// Integration event routed to the RabbitMQ bus.
/// </summary>
/// <param name="Text"> Content of the message. </param>
public sealed record RabbitPingEvent(string Text) : IIntegrationEvent;
