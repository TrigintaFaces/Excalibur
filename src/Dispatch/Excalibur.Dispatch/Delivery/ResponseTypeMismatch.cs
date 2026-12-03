// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// The one error every typed dispatch path raises when the produced response is not the requested type.
/// </summary>
internal static class ResponseTypeMismatch
{
	internal static InvalidOperationException Create(object value, Type expected)
		=> new($"Dispatch produced a response of type {value.GetType().FullName}, but the caller requested {expected.FullName}.");
}
