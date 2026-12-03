// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.CloudEvents;

[Trait("Category", "Unit")]
[Trait("Component", "Dispatch")]
[Trait("Pattern", "Contract")]
public sealed class PublicRegistryRegistrationShould
{
    [Fact]
    public async Task ResolveAndUseSchemaRegistryWithoutNamingItsImplementation()
    {
        var services = new ServiceCollection();
        services.AddDispatch(builder => builder.AddCloudEvents().AddInMemorySchemaRegistry());
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ISchemaRegistry>();
        const string schema = "{\"type\":\"object\"}";
        await registry.RegisterSchemaAsync("order.created", "1", schema, CancellationToken.None);
        (await registry.GetSchemaAsync("order.created", "1", CancellationToken.None)).ShouldBe(schema);
        (await registry.GetVersionsAsync("order.created", CancellationToken.None)).ShouldContain("1");
        (await registry.GetSchemaAsync("order.created", "2", CancellationToken.None)).ShouldBeNull();
        provider.GetRequiredService<ISchemaRegistry>().ShouldBeSameAs(registry);
    }

    [Fact]
    public void ResolveAndUseMapperRegistryThroughItsPublicInterfaceFactory()
    {
        var services = new ServiceCollection();
        services.AddMessageMapping();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var registry = provider.GetRequiredService<IMessageMapperRegistry>();
        var mapper = A.Fake<IMessageMapper>();
        A.CallTo(() => mapper.Name).Returns("consumer-mapper");
        A.CallTo(() => mapper.SourceTransport).Returns("source");
        A.CallTo(() => mapper.TargetTransport).Returns("target");
        registry.Register(mapper);
        registry.GetMapper("source", "target").ShouldBeSameAs(mapper);
        registry.HasMapper("source", "target").ShouldBeTrue();
        registry.GetMapper("missing", "target").ShouldBeNull();
        provider.GetRequiredService<IMessageMapperRegistry>().ShouldBeSameAs(registry);
    }
}
