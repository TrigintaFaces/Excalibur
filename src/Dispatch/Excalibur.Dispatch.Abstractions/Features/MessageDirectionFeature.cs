// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Features;

/// <summary>
/// Default implementation of <see cref="IMessageDirectionFeature"/>.
/// </summary>
public sealed class MessageDirectionFeature : IMessageDirectionFeature
{
	/// <inheritdoc />
	public MessageDirection Direction { get; set; }
}
