// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance.KeyRotation;

/// <summary>
/// Time bounds for key rotation operations.
/// </summary>
/// <remarks>
/// Automatic rotation is serialised within one process only. It takes no lock that another instance
/// can see, so a deployment that runs the rotation service on more than one instance must arrange for
/// a single instance to run it, for example by leader election or by enabling it on one instance.
/// </remarks>
public sealed class KeyRotationLockOptions
{
	/// <summary>
	/// Gets or sets the timeout for individual rotation operations.
	/// </summary>
	public TimeSpan RotationTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
