// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;
using Excalibur.Outbox.SqlServer;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

namespace Excalibur.Outbox.Tests.SqlServer;

/// <summary>
/// The SQL Server registration that names no header metadata must still produce a store that can prepare.
/// It previously fell back to the reflection constructor, which declines the preparation capability, so a
/// consumer on default configuration could not stage an integration event raised by an event-sourced
/// aggregate — and that fallback was also the one path on this provider that cannot be published with
/// Native AOT.
/// </summary>
public sealed class SqlServerDefaultHeaderMetadataShould
{
	private const string ConnectionString = "Server=(local);Database=ExcaliburTests;Trusted_Connection=True;";

	[Fact]
	public void OfferThePreparationCapabilityWhenNoHeaderMetadataIsRegistered()
	{
		var services = new ServiceCollection();
		services.AddSingleton<ILogger<SqlServerOutboxStore>>(NullLogger<SqlServerOutboxStore>.Instance);
		_ = services.AddSqlServerOutboxStore(options => options.ConnectionString = ConnectionString);

		using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredService<IOutboxStore>();

		var preparer = store.GetService(typeof(IOutboxPreparer));

		preparer.ShouldNotBeNull(
			"a consumer who registers no header metadata must still be able to stage an integration event");
	}

	[Fact]
	public void LetAnExplicitRegistrationReplaceTheDefault()
	{
		var explicitSerialization = new OutboxMetadataSerialization(
			static options => new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());

		var services = new ServiceCollection();
		services.AddSingleton<ILogger<SqlServerOutboxStore>>(NullLogger<SqlServerOutboxStore>.Instance);
		_ = services.AddOutboxMetadataSerialization(explicitSerialization);
		_ = services.AddSqlServerOutboxStore(options => options.ConnectionString = ConnectionString);

		using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredService<IOutboxStore>();

		store.GetService(typeof(IOutboxPreparer)).ShouldNotBeNull(
			"an explicitly registered configuration must still select the generated route");
	}
}
