// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Compliance;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.AuditLogging.Splunk.Tests;

/// <summary>
/// Locks the Splunk HEC audit exporter registration onto the typed client it configures.
/// The entry point added a second descriptor by implementation type, and that one wins on resolve,
/// so the exporter a consumer actually got was built from the container's plain HttpClient --
/// carrying none of the configuration AddHttpClient applied. Neither the resilience handler nor the primary handler that honours ValidateCertificate reached it.
/// The HttpClient timeout is the discriminator: the plain client's default is 100 seconds.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class SplunkAuditRegistrationShould
{
	private static HttpClient HttpClientOf(object instance)
	{
		var field = instance.GetType()
			.GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
			.SingleOrDefault(f => f.FieldType == typeof(HttpClient));

		field.ShouldNotBeNull(
			$"{instance.GetType().Name} no longer holds an HttpClient field; this lock needs updating.");

		return (HttpClient)field.GetValue(instance)!;
	}

	[Fact]
	public void GiveTheExporterTheConfiguredTypedClient()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
#pragma warning disable IL2026, IL3050
		_ = services.AddSplunkAuditExporter(splunk => splunk.HecEndpoint(new Uri("https://splunk.local:8088/services/collector")).HecToken("test-token"));
#pragma warning restore IL2026, IL3050

		using var provider = services.BuildServiceProvider(
			new ServiceProviderOptions { ValidateScopes = true });

		var exporter = provider.GetRequiredService<IAuditLogExporter>();

		HttpClientOf(exporter).Timeout.ShouldBe(TimeSpan.FromSeconds(120));
	}

	[Fact]
	public void RegisterTheExporterExactlyOnce()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
#pragma warning disable IL2026, IL3050
		_ = services.AddSplunkAuditExporter(splunk => splunk.HecEndpoint(new Uri("https://splunk.local:8088/services/collector")).HecToken("test-token"));
#pragma warning restore IL2026, IL3050

		services.Count(d => d.ServiceType == typeof(IAuditLogExporter)).ShouldBe(1);
	}

	/// <summary>
	/// Splunk is added alongside any exporter registered before it, as every sibling exporter package does. A
	/// TryAdd here silently dropped Splunk whenever another SIEM exporter came first.
	/// </summary>
	[Fact]
	public void JoinTheExportersAlreadyRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTransient(_ => A.Fake<IAuditLogExporter>());
#pragma warning disable IL2026, IL3050
		_ = services.AddSplunkAuditExporter(splunk => splunk.HecEndpoint(new Uri("https://splunk.local:8088/services/collector")).HecToken("test-token"));
#pragma warning restore IL2026, IL3050

		using var provider = services.BuildServiceProvider();

		provider.GetServices<IAuditLogExporter>().ShouldContain(e => e is SplunkAuditExporter);
	}
}
