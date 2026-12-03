// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace HealthcareApi.Features.Prescriptions.Events;

public record PrescriptionCreated(
	Guid PrescriptionId,
	Guid PatientId,
	string Medication) : IDispatchEvent;
