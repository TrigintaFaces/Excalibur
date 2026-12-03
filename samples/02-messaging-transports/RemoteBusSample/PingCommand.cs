// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Application.Requests.Commands;

namespace RemoteBusSample;

// Convention-based: ActivityDisplayName = "Ping", ActivityDescription = "RemoteBusSample: Ping"
public sealed class PingCommand : CommandBase<string>
{
	public string Text { get; init; } = string.Empty;
}
