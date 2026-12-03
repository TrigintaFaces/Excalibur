// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Prescriptions.Shared;

namespace HealthcareApi.Features.Prescriptions.GetPrescription;

public sealed class GetPrescriptionHandler : IActionHandler<GetPrescriptionQuery, PrescriptionDto>
{
	private readonly IPrescriptionRepository _repository;

	public GetPrescriptionHandler(IPrescriptionRepository repository)
	{
		_repository = repository;
	}

	public ValueTask<PrescriptionDto> HandleAsync(GetPrescriptionQuery action, IMessageContext context, CancellationToken cancellationToken)
	{
		var prescription = _repository.GetById(action.PrescriptionId)
			?? throw new KeyNotFoundException($"Prescription {action.PrescriptionId} not found.");

		return ValueTask.FromResult(prescription);
	}
}
