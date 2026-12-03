// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Grpc.Core;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// The response of a method whose handler returns no value. It is written as a zero-length payload,
/// which is the encoding of <c>google.protobuf.Empty</c>, so a client generated from a <c>.proto</c>
/// that declares <c>returns (google.protobuf.Empty)</c> reads it unchanged.
/// </summary>
internal sealed class DispatchGrpcEmpty
{
	internal static readonly DispatchGrpcEmpty Instance = new();

	internal static readonly Marshaller<DispatchGrpcEmpty> Marshaller =
		Marshallers.Create(static _ => [], static _ => Instance);

	private DispatchGrpcEmpty()
	{
	}
}
