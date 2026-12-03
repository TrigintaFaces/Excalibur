// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Options.Delivery;

/// <summary>
/// Refuses a host in which the inbox store the pipeline is given is not the store start-up validated.
/// </summary>
/// <remarks>
/// The inbox middleware takes <see cref="IInboxStore"/> without a key; the capability guards and the inbox
/// processor read the <c>"default"</c> key. Inbox delivery forwards the first to the second, so they differ only
/// when the host registered a non-keyed store of its own. An absent store is another guard's refusal.
/// </remarks>
internal sealed class InboxStoreIdentityValidator(IServiceProvider services) : IValidateOptions<InboxOptions>
{
	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, InboxOptions options)
	{
		var validated = services.GetKeyedService<IInboxStore>("default");
		var used = services.GetService<IInboxStore>();

		return validated is null || used is null || ReferenceEquals(validated, used)
			? ValidateOptionsResult.Success
			: ValidateOptionsResult.Fail(
				"Two different inbox stores are registered. The inbox middleware uses the IInboxStore registered " +
				$"without a key ('{used.GetType().FullName}'), while start-up validation and the inbox processor " +
				$"use the one registered under the \"default\" key ('{validated.GetType().FullName}'). Messages " +
				"would be deduplicated against a store whose capabilities nothing checked. Register one inbox " +
				"store, or register the same instance under both.");
	}
}
