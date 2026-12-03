// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace HealthcareApi.Features.Patients.UpdatePatientInfo;

/// <summary>
/// Command to update a patient's contact information. No return value (202 Accepted).
/// </summary>
public record UpdatePatientInfoCommand(
	Guid PatientId,
	string? Email,
	string? Phone) : IDispatchAction;
