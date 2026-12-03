// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging;

/// <summary>
/// The registration every relational provider's <c>Add*AuditExport</c> performs, so the forwarder, its options
/// and its validation are wired identically whichever store writes the intents.
/// </summary>
internal static class AuditExportRegistration
{
	public static IServiceCollection AddAuditExport<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOutbox>(
		IServiceCollection services,
		Action<AuditExportOptions>? configure)
		where TOutbox : class, IAuditExportOutbox
	{
		ArgumentNullException.ThrowIfNull(services);

		var builder = services.AddOptions<AuditExportOptions>();
		if (configure is not null)
		{
			_ = builder.Configure(configure);
		}

		_ = builder.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<AuditExportOptions>, AuditExportOptionsValidator>());

		// The store resolves the concrete outbox to write intents in its own transaction; the forwarder drives it
		// through the shared contract. One instance serves both.
		services.TryAddSingleton<TOutbox>();
		services.TryAddSingleton<IAuditExportOutbox>(sp => sp.GetRequiredService<TOutbox>());
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AuditExportForwarder>());
		return services;
	}
}
