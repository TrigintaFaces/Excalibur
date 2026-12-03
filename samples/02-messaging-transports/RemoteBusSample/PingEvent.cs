// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace RemoteBusSample;

/// <summary>
/// Integration event for remote bus communication.
/// </summary>
/// <param name="Message"> Content of the message. </param>
public sealed record PingEvent(string Message) : IIntegrationEvent;
