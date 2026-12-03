// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.EventSourcing.Gcs;

namespace Excalibur.EventSourcing.Tests.TieredStorage;

/// <summary>
/// The Google Cloud Storage cold store cannot run without dynamic code, and says so at registration and on
/// its public entry point rather than on the first storage call.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class GcsAheadOfTimeSupportShould
{
	[Fact]
	public void RefuseByNameWhereDynamicCodeIsUnavailable()
	{
		var exception = Should.Throw<PlatformNotSupportedException>(
			static () => GcsAheadOfTimeSupport.ThrowIfUnsupported(dynamicCodeSupported: false));

		exception.Message.ShouldContain("Excalibur.EventSourcing.Gcs");
		exception.Message.ShouldContain("Amazon S3 or Azure Blob");
	}

	[Fact]
	public void AllowRegistrationWhereDynamicCodeIsAvailable() =>
		Should.NotThrow(static () => GcsAheadOfTimeSupport.ThrowIfUnsupported(dynamicCodeSupported: true));

	[Fact]
	public void DeclareBothRequirementsOnThePublicRegistration()
	{
		var registration = typeof(Microsoft.Extensions.DependencyInjection.GcsColdEventStoreExtensions)
			.GetMethod("UseGcsColdEventStore", BindingFlags.Public | BindingFlags.Static)
			.ShouldNotBeNull();

		registration.GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldNotBeNull().Message.ShouldBe(GcsAheadOfTimeSupport.Message);
		registration.GetCustomAttribute<RequiresDynamicCodeAttribute>().ShouldNotBeNull().Message.ShouldBe(GcsAheadOfTimeSupport.Message);
	}
}
