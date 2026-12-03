// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Mvc;

namespace HealthcareApi.Features.Patients.GetPatient;

/// <summary>
/// API request DTO for GET endpoints. [FromRoute] binds the ID from the URL path.
/// </summary>
public sealed class GetPatientRequest
{
	[FromRoute(Name = "id")]
	public Guid Id { get; init; }
}
