// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Security;
using Excalibur.Security.SqlServer;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the SQL Server signature replay store.
/// </summary>
public static class SqlServerSignatureReplayStoreServiceCollectionExtensions
{
	/// <summary>
	/// Records accepted signatures in SQL Server, so a replay is refused by every instance connected to the same
	/// database, and a record survives a restart because a write is durable before it is acknowledged.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configures the store; <see cref="SqlServerSignatureReplayStoreOptions.ConnectionString"/> is required.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// Apply the script the package ships (<c>scripts/001_CreateSignatureReplaySchema.sql</c>) to the database
	/// first. The store replaces the per-process default whether it is registered before or after
	/// <c>AddMessageSigning</c>.
	/// </remarks>
	public static IServiceCollection AddSqlServerSignatureReplayStore(
		this IServiceCollection services,
		Action<SqlServerSignatureReplayStoreOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<SqlServerSignatureReplayStoreOptions>().Configure(configure).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SqlServerSignatureReplayStoreOptions>, SqlServerSignatureReplayStoreOptionsValidator>());

		_ = services.RemoveAll<ISignatureReplayStore>();
		_ = services.AddSingleton<ISignatureReplayStore>(static sp =>
			new SqlServerSignatureReplayStore(sp.GetRequiredService<IOptions<SqlServerSignatureReplayStoreOptions>>()));

		return services;
	}
}
