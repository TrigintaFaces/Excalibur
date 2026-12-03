// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace HealthcareApi.Features.Prescriptions.CreatePrescription;

public sealed class CreatePrescriptionRequest
{
	public required Guid PatientId { get; init; }
	public required string Medication { get; init; }
	public required string Dosage { get; init; }
	public required int DaysSupply { get; init; }
}
