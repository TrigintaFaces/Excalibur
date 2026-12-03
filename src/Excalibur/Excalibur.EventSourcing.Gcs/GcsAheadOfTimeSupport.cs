// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Gcs;

/// <summary>
/// States, in one place, that this provider cannot run without dynamic code, and refuses to register there.
/// </summary>
internal static class GcsAheadOfTimeSupport
{
	internal const string Message =
		"Excalibur.EventSourcing.Gcs is not supported with trimming or Native AOT: the Google Cloud Storage "
		+ "client library (Google.Apis) builds every request by reflecting over the request object and "
		+ "serializes with a reflection-based serializer. Use the Amazon S3 or Azure Blob cold event store, or "
		+ "publish this application without Native AOT.";

	/// <summary>
	/// Throws when the host cannot run dynamic code. The caller passes
	/// <see cref="System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"/>; the parameter
	/// exists so the refusal can be exercised by a test on a host that does support dynamic code.
	/// </summary>
	internal static void ThrowIfUnsupported(bool dynamicCodeSupported)
	{
		if (!dynamicCodeSupported)
		{
			throw new PlatformNotSupportedException(Message);
		}
	}
}
