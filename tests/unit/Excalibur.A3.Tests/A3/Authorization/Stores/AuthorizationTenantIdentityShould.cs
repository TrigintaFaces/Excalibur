// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;

namespace Excalibur.Tests.A3.Authorization.Stores;

[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Pattern", "STORE")]
public sealed class AuthorizationTenantIdentityShould
{
    [Fact]
    public void PreserveExactTenantSetsAcrossCatalogueSnapshotAndRevocationInputs()
    {
        string[] tenants = ["Tenant", "tenant", "tenant ", " tenant", "__untenanted__", "__untenanted__ "];
        var catalogue = new ActivityGroupCatalogue(tenants.Concat(tenants).Select(
            tenant => new ActivityGroupEntry(tenant, "Group", "Read")));
        catalogue.TenantIds.ShouldBe(tenants);
        catalogue.Entries.Count.ShouldBe(tenants.Length);
        var snapshot = new ActivityGroupGrantSnapshot(tenants.Concat(tenants).Select(
            tenant => new ActivityGroupGrantEntry("user", null, tenant, "ActivityGroup", "Group", null, "actor")));
        snapshot.Entries.Select(entry => entry.TenantId).ShouldBe(tenants);
        foreach (var tenant in tenants)
        {
            GrantRevocationScope.ForTenant(tenant).TenantId.ShouldBe(tenant);
            new GrantRevocationScope(tenant).TenantId.ShouldBe(tenant);
            GrantRevocationScope.ForTenant(tenant).IsAllTenants.ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void RefuseEmptyTenantInEveryInput(string tenant)
    {
        Should.Throw<ArgumentException>(() => new ActivityGroupCatalogue([new(tenant, "Group", "Read")]));
        Should.Throw<ArgumentException>(() => new ActivityGroupGrantSnapshot([new("user", null, tenant, "ActivityGroup", "Group", null, "actor")]));
        Should.Throw<ArgumentException>(() => new GrantRevocationScope(tenant));
        Should.Throw<ArgumentException>(() => GrantRevocationScope.ForTenant(tenant));
    }

    [Fact]
    public void EnforceTheTenantWidthWithoutTrimming()
    {
        var tenant = new string('t', 63) + " ";
        GrantRevocationScope.ForTenant(tenant).TenantId.ShouldBe(tenant);
        new ActivityGroupCatalogue([new(tenant, "Group", "Read")]).Entries.ShouldHaveSingleItem().TenantId.ShouldBe(tenant);
        new ActivityGroupGrantSnapshot([new("user", null, tenant, "ActivityGroup", "Group", null, "actor")])
            .Entries.ShouldHaveSingleItem().TenantId.ShouldBe(tenant);
        var oversized = tenant + " ";
        Should.Throw<ArgumentException>(() => new ActivityGroupCatalogue([new(oversized, "Group", "Read")]));
        Should.Throw<ArgumentException>(() => new ActivityGroupGrantSnapshot([new("user", null, oversized, "ActivityGroup", "Group", null, "actor")]));
        Should.Throw<ArgumentException>(() => new GrantRevocationScope(oversized));
        Should.Throw<ArgumentException>(() => GrantRevocationScope.ForTenant(oversized));
    }

    [Fact]
    public void PreserveNonTenantValidationAndExplicitEstateScope()
    {
        Should.Throw<ArgumentException>(() => new ActivityGroupCatalogue([new("tenant ", "Group ", "Read")]));
        Should.Throw<ArgumentException>(() => new ActivityGroupCatalogue([new("tenant ", "Group", "Read ")]));
        Should.Throw<ArgumentException>(() => new ActivityGroupGrantSnapshot([new("user ", null, "tenant ", "ActivityGroup", "Group", null, "actor")]));
        Should.Throw<ArgumentException>(() => new GrantRevocationScope(null));
        Should.Throw<ArgumentException>(() => new GrantRevocationScope("tenant", true));
        GrantRevocationScope.AllTenants.IsAllTenants.ShouldBeTrue();
        GrantRevocationScope.AllTenants.TenantId.ShouldBeNull();
    }
}
