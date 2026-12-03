// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch.Patterns.ClaimCheck;

namespace Excalibur.Dispatch.CloudNativePatterns.Examples.ClaimCheck;

public class ClaimCheckEnvelope
{
	public ClaimCheckReference ClaimCheckReference { get; set; } = null!;
	public string MessageType { get; set; } = string.Empty;
	public DateTimeOffset Timestamp { get; set; }
}
