// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.Data;
using Excalibur.Data.SqlServer.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Integration.Tests.Authorization;

[Collection(ContainerCollections.SqlServer)]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class SqlServerAuthorizationTenantIdentityShould(SqlServerFixture fixture) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _user = "tenant-" + Guid.NewGuid().ToString("N");

    public async ValueTask InitializeAsync()
    {
        await ShippedGrantSchema.ProvisionSqlServerAsync(fixture.ConnectionString, false, Ct);
        await ShippedActivityGroupSchema.ProvisionSqlServerAsync(fixture.ConnectionString, Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("tenant", "tenant ")]
    [InlineData("tenant ", "tenant")]
    [InlineData("__untenanted__", "__untenanted__ ")]
    [InlineData("__untenanted__ ", "__untenanted__")]
    public async Task KeepGrantReadsUpdatesDeletesAndRevocationInTheExactTenant(string firstTenant, string secondTenant)
    {
        using var db = NewDb();
        var store = new SqlServerGrantStore(db);
        await store.SaveGrantAsync(Grant(firstTenant, "first"), Ct);
        (await store.GetGrantAsync(_user, secondTenant, "Activity", "Read", Ct)).ShouldBeNull();
        (await store.GrantExistsAsync(_user, secondTenant, "Activity", "Read", Ct)).ShouldBeFalse();
        (await store.GetMatchingGrantsAsync(secondTenant, _user, null, null, Ct)).ShouldBeEmpty();
        await store.SaveGrantAsync(Grant(secondTenant, "second"), Ct);
        (await store.GetAllGrantsAsync(_user, Ct)).Count.ShouldBe(2);
        (await store.GetGrantAsync(_user, firstTenant, "Activity", "Read", Ct)).ShouldNotBeNull().FullName.ShouldBe("first");
        (await store.GetGrantAsync(_user, secondTenant, "Activity", "Read", Ct)).ShouldNotBeNull().FullName.ShouldBe("second");
        await store.SaveGrantAsync(Grant(firstTenant, "updated"), Ct);
        (await store.GetGrantAsync(_user, secondTenant, "Activity", "Read", Ct)).ShouldNotBeNull().FullName.ShouldBe("second");
        await store.DeleteGrantAsync(_user, firstTenant, "Activity", "Read", "actor", DateTimeOffset.UtcNow, Ct);
        (await store.GetAllGrantsAsync(_user, Ct)).ShouldHaveSingleItem().TenantId.ShouldBe(secondTenant);
        await store.SaveGrantAsync(Grant(firstTenant, "again"), Ct);
        var request = new GrantRevocationRequest(Guid.NewGuid(), _user, GrantRevocationScope.ForTenant(firstTenant), "actor");
        var revoked = await store.RevokeAllAsync(request, Ct);
        revoked.RevokedCount.ShouldBe(1);
        (await store.RevokeAllAsync(request, Ct)).ShouldBe(revoked);
        var remaining = await store.ReadUserSnapshotAsync(_user, true, Ct);
        remaining.Grants.ShouldHaveSingleItem().TenantId.ShouldBe(secondTenant);
        var all = await store.RevokeAllAsync(new GrantRevocationRequest(Guid.NewGuid(), _user, GrantRevocationScope.AllTenants, "actor"), Ct);
        all.RevokedCount.ShouldBe(1);
    }

    [Theory]
    [InlineData("tenant", "tenant ")]
    [InlineData("tenant ", "tenant")]
    [InlineData("__untenanted__", "__untenanted__ ")]
    [InlineData("__untenanted__ ", "__untenanted__")]
    public async Task KeepActivityGroupIdentityAndDeletionInTheExactTenant(string firstTenant, string secondTenant)
    {
        using var db = NewDb();
        var store = new SqlServerActivityGroupStore(db, Microsoft.Extensions.Options.Options.Create(new SqlServerAuthorizationOptions()));
        await store.DeleteActivityGroupsForTenantAsync(firstTenant, Ct);
        await store.DeleteActivityGroupsForTenantAsync(secondTenant, Ct);
        var group = "group-" + Guid.NewGuid().ToString("N");
        (await store.CreateActivityGroupAsync(firstTenant, group, "Read", Ct)).ShouldBe(1);
        (await store.ActivityGroupExistsAsync(secondTenant, group, Ct)).ShouldBeFalse();
        (await store.FindActivityGroupsAsync(secondTenant, Ct)).ShouldBeEmpty();
        (await store.CreateActivityGroupAsync(secondTenant, group, "Read", Ct)).ShouldBe(1);
        (await store.CreateActivityGroupAsync(firstTenant, group, "Read", Ct)).ShouldBe(0);
        (await store.FindActivityGroupsAsync(firstTenant, Ct)).ShouldHaveSingleItem();
        (await store.FindActivityGroupsAsync(secondTenant, Ct)).ShouldHaveSingleItem();
        (await store.DeleteActivityGroupsForTenantAsync(firstTenant, Ct)).ShouldBe(1);
        (await store.ActivityGroupExistsAsync(secondTenant, group, Ct)).ShouldBeTrue();
        (await store.DeleteActivityGroupsForTenantAsync(secondTenant, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task ReturnBothPreviousTenantIdentitiesAfterCatalogueReplacement()
    {
        using var db = NewDb();
        var store = new SqlServerActivityGroupStore(db, Microsoft.Extensions.Options.Options.Create(new SqlServerAuthorizationOptions()));
        var tenant = "previous-" + Guid.NewGuid().ToString("N");
        await store.CreateActivityGroupAsync(tenant, "First", "Read", Ct);
        await store.CreateActivityGroupAsync(tenant + " ", "Second", "Read", Ct);
        var previous = await store.ReplaceAllActivityGroupsAsync(new ActivityGroupCatalogue(
            [new ActivityGroupEntry("replacement", "New", "Read")]), Ct);
        previous.ShouldContain(tenant);
        previous.ShouldContain(tenant + " ");
    }

    [Fact]
    public async Task PreserveOrdinalTenantSetsInCatalogueAndGrantReplacement()
    {
        using var db = NewDb();
        var groups = new SqlServerActivityGroupStore(db, Microsoft.Extensions.Options.Options.Create(new SqlServerAuthorizationOptions()));
        string[] tenants = ["Replacement", "replacement", "replacement "];
        var catalogue = new ActivityGroupCatalogue(tenants.Select(tenant => new ActivityGroupEntry(tenant, "SameGroup", "Read")));
        await groups.ReplaceAllActivityGroupsAsync(catalogue, Ct);
        foreach (var tenant in tenants)
        {
            (await groups.FindActivityGroupsAsync(tenant, Ct)).ShouldHaveSingleItem();
        }
        var previous = await groups.ReplaceAllActivityGroupsAsync(catalogue, Ct);
        previous.Order(StringComparer.Ordinal).ShouldBe(tenants.Order(StringComparer.Ordinal));
        var grants = new SqlServerGrantStore(db);
        await grants.ReplaceActivityGroupGrantsForUserAsync(_user, "ActivityGroup", new ActivityGroupGrantSnapshot(
            tenants.Select(tenant => new ActivityGroupGrantEntry(_user, null, tenant, "ActivityGroup", "SameGroup", null, "actor"))), Ct);
        (await grants.GetAllGrantsAsync(_user, Ct)).Select(grant => grant.TenantId).Order(StringComparer.Ordinal)
            .ShouldBe(tenants.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task StoreMaximumWidthNaturalKeysWithTheTenantLengthComponent()
    {
        using var db = NewDb();
        var tenant = new string('t', 63) + " ";
        var groups = new SqlServerActivityGroupStore(db, Microsoft.Extensions.Options.Options.Create(new SqlServerAuthorizationOptions()));
        var name = new string('n', 128);
        var activity = new string('a', 256);
        await groups.CreateActivityGroupAsync(tenant, name, activity, Ct);
        (await groups.ActivityGroupExistsAsync(tenant, name, Ct)).ShouldBeTrue();
        var user = new string('u', 128);
        var type = new string('g', 64);
        var qualifier = new string('q', 192);
        var grants = new SqlServerGrantStore(db);
        await grants.SaveGrantAsync(new Grant(user, null, tenant, type, qualifier, null, "actor", DateTimeOffset.UtcNow), Ct);
        (await grants.GetGrantAsync(user, tenant, type, qualifier, Ct)).ShouldNotBeNull();
    }

    private DomainDb NewDb() => new(new SqlConnection(fixture.ConnectionString));
    private Grant Grant(string tenant, string name) => new(_user, name, tenant, "Activity", "Read", null, "actor", DateTimeOffset.UtcNow);
}

