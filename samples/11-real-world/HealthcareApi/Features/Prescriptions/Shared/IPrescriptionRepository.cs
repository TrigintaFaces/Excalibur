// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace HealthcareApi.Features.Prescriptions.Shared;

public interface IPrescriptionRepository
{
	void Add(PrescriptionDto prescription);
	PrescriptionDto? GetById(Guid id);
}
