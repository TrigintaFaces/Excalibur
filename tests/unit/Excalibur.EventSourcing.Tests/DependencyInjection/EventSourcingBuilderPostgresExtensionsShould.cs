// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Unit tests for <see cref="EventSourcingBuilderPostgresExtensions"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class EventSourcingBuilderPostgresExtensionsShould
{
	private const string TestConnectionString = "Host=localhost;Database=TestDb;Username=test;Password=test;";

	private static IEventSourcingBuilder CreateBuilder(ServiceCollection? services = null)
	{
		var svc = services ?? new ServiceCollection();
		return new ExcaliburEventSourcingBuilder(svc);
	}

    [Fact]
    public void DeclareProvenanceBeforeResolvingFromAFrozenCollection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        CreateBuilder(services).UsePostgres(pg => pg.ConnectionString(TestConnectionString));
        services.Count(d => d.ServiceType == typeof(GlobalStreamReaderProvenance)).ShouldBe(1);
        services.MakeReadOnly();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IGlobalStreamQuery>().ShouldNotBeNull();
        provider.GetServices<GlobalStreamReaderProvenance>().ShouldHaveSingleItem().ProviderName.ShouldBe("UsePostgres");
    }

    [Fact]
    public void PreserveEveryRegistrationDeclarationEvenWhenReaderTryAddIsANoOp()
    {
        var services = new ServiceCollection();
        var builder = CreateBuilder(services);
        builder.UsePostgres(pg => pg.ConnectionString(TestConnectionString));
        builder.UsePostgres(pg => pg.ConnectionString(TestConnectionString));
        services.Count(d => d.ServiceType == typeof(IGlobalStreamQuery)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(GlobalStreamReaderProvenance)).ShouldBe(2);
    }

    [Fact]
    public void PreserveACustomReaderAndStillDeclareTheProvider()
    {
        var services = new ServiceCollection();
        var custom = A.Fake<IGlobalStreamQuery>();
        services.AddSingleton(custom);
        CreateBuilder(services).UsePostgres(pg => pg.ConnectionString(TestConnectionString));
        services.MakeReadOnly();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IGlobalStreamQuery>().ShouldBeSameAs(custom);
        provider.GetServices<GlobalStreamReaderProvenance>().ShouldHaveSingleItem().ProviderName.ShouldBe("UsePostgres");
    }

	#region UsePostgres(Action<IPostgresEventSourcingBuilder>) Tests

	[Fact]
	public void ThrowArgumentNullException_WhenBuilderIsNull_ForConfigureOverload()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((IEventSourcingBuilder)null!).UsePostgres((Action<IPostgresEventSourcingBuilder>)(_ => { })));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenConfigureIsNull()
	{
		// Arrange
		var builder = CreateBuilder();

		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			builder.UsePostgres((Action<IPostgresEventSourcingBuilder>)null!));
	}

	[Fact]
	public void ReturnSameBuilder_ForFluentChaining_ConfigureOverload()
	{
		// Arrange
		var builder = CreateBuilder();

		// Act
		var result = builder.UsePostgres(pg =>
		{
			pg.ConnectionString(TestConnectionString);
		});

		// Assert
		result.ShouldBeSameAs(builder);
	}

	[Fact]
	public void InvokeConfigureAction_WhenCalledWithBuilder()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateBuilder(services);
		var configureInvoked = false;

		// Act
		builder.UsePostgres(pg =>
		{
			pg.ConnectionString(TestConnectionString);
			configureInvoked = true;
		});

		// Assert
		configureInvoked.ShouldBeTrue();
	}

	[Fact]
	public void RegisterPostgresEventSourcingOptions_WhenCalledWithBuilder()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateBuilder(services);

		// Act
		builder.UsePostgres(pg =>
		{
			pg.ConnectionString(TestConnectionString);
		});

		// Assert
		var provider = services.BuildServiceProvider();
		var options = provider.GetService<IOptions<PostgresEventSourcingOptions>>();
		options.ShouldNotBeNull();
	}

	[Fact]
	public void RegisterEventStore_WhenCalledWithBuilder()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateBuilder(services);

		// Act
		builder.UsePostgres(pg =>
		{
			pg.ConnectionString(TestConnectionString);
		});

		// Assert
		services.ShouldContain(sd => sd.ServiceType == typeof(PostgresEventStore));
	}

	#endregion

	#region Fluent Chaining Tests

	[Fact]
	public void SupportFluentChaining_WithOtherBuilderMethods()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateBuilder(services);

		// Act
		var result = builder
			.UsePostgres(pg => pg.ConnectionString(TestConnectionString))
			.UseIntervalSnapshots(100);

		// Assert
		result.ShouldBeSameAs(builder);
	}

	#endregion
}
