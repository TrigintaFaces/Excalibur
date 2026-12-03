// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace HealthcareApi.Features.Patients.UpdatePatientInfo;

/// <summary>
/// API request DTO for updating patient information.
/// </summary>
public sealed class UpdatePatientInfoRequest
{
	public string? Email { get; init; }
	public string? Phone { get; init; }
}
