// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Performance.Benchmarks;

/// <summary>
/// One message context for benchmark arms that call a handler or an invoker directly, so the arm measures the
/// call and not the allocation of a context for it.
/// </summary>
internal static class SharedHandlerContext
{
	internal static readonly IMessageContext Instance = new MessageContext();
}
