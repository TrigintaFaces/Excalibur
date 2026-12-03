// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// How the tenant of a message received on an endpoint is decided.
/// </summary>
public enum EndpointTenancy
{
	/// <summary>The host's tenant applies; any tenant named on the message is ignored.</summary>
	Single = 0,

	/// <summary>
	/// The endpoint's configured tenant applies. A message naming a different tenant is dead-lettered.
	/// </summary>
	PerEndpoint = 1,

	/// <summary>
	/// The tenant comes from the message: the CloudEvents <c>tenantid</c> extension, else the
	/// <c>tenant-id</c> property. A message naming none, or naming two that disagree, is dead-lettered.
	/// Anyone who can write to the broker can name any tenant, so broker write permission is the trust
	/// boundary.
	/// </summary>
	FromMessage = 2,
}
