// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using HealthcareApi.Features.Patients.Shared;

namespace HealthcareApi.Features.Patients.GetPatient;

public sealed class GetPatientHandler : IActionHandler<GetPatientQuery, PatientDto>
{
	private readonly IPatientRepository _repository;

	public GetPatientHandler(IPatientRepository repository)
	{
		_repository = repository;
	}

	public ValueTask<PatientDto> HandleAsync(GetPatientQuery action, IMessageContext context, CancellationToken cancellationToken)
	{
		var patient = _repository.GetById(action.PatientId)
			?? throw new KeyNotFoundException($"Patient {action.PatientId} not found.");

		return ValueTask.FromResult(patient);
	}
}
