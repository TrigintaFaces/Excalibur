// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.Saga.DependencyInjection;

/// <summary>
/// Startup-time prerequisite validator that fails loud at <see cref="IHost.StartAsync"/> when timeout
/// delivery would run on the in-memory timeout store while saga state is kept in a store that is not
/// in-memory, unless the host accepted that through
/// <see cref="SagaTimeoutOptions.AllowVolatileTimeoutStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Registering timeout delivery registers the in-memory timeout store unless another timeout store is
/// already registered, and saga state and timeout storage are chosen separately. A saga store that
/// survives a restart beside a timeout store that does not leaves, after the restart, saga state waiting
/// for timeouts that no longer exist. Nothing reports it: the saga simply never advances.
/// </para>
/// <para>
/// The saga store is judged in-memory when the store the host resolves is the in-memory store itself or
/// is the registration the in-memory opt-in made, which is how a decorated in-memory store is still
/// recognised. No saga store at all is a different defect, reported by the saga prerequisite validator.
/// </para>
/// <para>
/// AOT-safe: the probes are service resolutions and type tests — no reflection, no assembly scanning.
/// </para>
/// </remarks>
internal sealed class SagaTimeoutStorePrerequisiteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;
	private readonly IOptions<SagaTimeoutOptions> _options;

	public SagaTimeoutStorePrerequisiteValidator(IServiceProvider services, IOptions<SagaTimeoutOptions> options)
	{
		_services = services ?? throw new ArgumentNullException(nameof(services));
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		if (_options.Value.AllowVolatileTimeoutStore
			|| _services.GetService<ISagaTimeoutStore>() is not InMemorySagaTimeoutStore)
		{
			return;
		}

		var sagaStore = _services.GetKeyedService<ISagaStore>("default");
		if (sagaStore is null or InMemorySagaStore
			|| ReferenceEquals(sagaStore, _services.GetKeyedService<ISagaStore>("inmemory")))
		{
			return;
		}

		throw new InvalidOperationException(
			"Saga timeout delivery is configured with the in-memory timeout store, but saga state is kept in " +
			"a saga store that is not in-memory. Scheduled timeouts are held in process memory, so every " +
			"pending timeout is lost on restart while the saga state waiting for it survives, and those " +
			"sagas never advance. Either register a durable timeout store before timeout delivery is " +
			"registered (every saga provider's UseX() registers one; the in-memory default is " +
			"only added when no timeout store is registered yet, so a provider registered afterwards does " +
			"not replace it), or accept the loss explicitly by setting " +
			$"{nameof(SagaTimeoutOptions)}.{nameof(SagaTimeoutOptions.AllowVolatileTimeoutStore)} to true.");
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
