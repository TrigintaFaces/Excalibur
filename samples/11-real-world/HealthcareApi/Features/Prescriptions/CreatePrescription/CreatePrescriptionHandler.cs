// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Prescriptions.Shared;

namespace HealthcareApi.Features.Prescriptions.CreatePrescription;

public sealed class CreatePrescriptionHandler : IActionHandler<CreatePrescriptionCommand, CreatePrescriptionResult>
{
	private readonly IPrescriptionRepository _repository;

	public CreatePrescriptionHandler(IPrescriptionRepository repository)
	{
		_repository = repository;
	}

	public ValueTask<CreatePrescriptionResult> HandleAsync(
		CreatePrescriptionCommand action,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		var prescriptionId = Guid.NewGuid();

		_repository.Add(new PrescriptionDto
		{
			Id = prescriptionId,
			PatientId = action.PatientId,
			Medication = action.Medication,
			Dosage = action.Dosage,
			DaysSupply = action.DaysSupply,
			PrescribedAt = DateTimeOffset.UtcNow,
		});

		return ValueTask.FromResult(new CreatePrescriptionResult { PrescriptionId = prescriptionId });
	}
}
