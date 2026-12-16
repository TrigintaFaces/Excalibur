// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable CA2100 // SQL strings use a compile-time const table name in a test fixture.

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Independent (author≠impl, TestsDeveloper) NON-SKIPPED real-SQL-Server lock for the split between the
/// tenant-confined consumer read (<see cref="IMultiTransportOutboxStore.GetTransportDeliveriesAsync"/>) and
/// the estate-wide delivery-drain read (<see cref="IMultiTransportOutboxStoreAdmin.GetAllTenantsTransportDeliveriesAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// Before this fix, the interface exposed only one operation, reachable with any message id regardless of
/// which tenant's rows the caller could see — a caller scoped to tenant A supplying tenant B's message id
/// received B's delivery records. The fix binds the tenant as an explicit SQL predicate, evaluated by the
/// server, and moves the drain's unconfined read to a separate, named admin operation. This lock exercises
/// ordinary tenants and the untenanted partition on real SQL Server. Each owner case uses one globally
/// unique message id; the caller supplies its partition explicitly, rather than through ambient context.
/// Both null and the explicit untenanted sentinel exercise the public read's partition normalization.
/// Staging canonicalizes null to the sentinel before storage; these cases do not seed legacy physical
/// SQL NULL rows or establish coverage of that separate compatibility branch.
/// </para>
/// <para>
/// <b>Historical mutation evidence</b> (the pre-fix interface had no <c>tenantId</c> parameter at all, so
/// a test bound to the new signature cannot compile against the old one): removing the
/// <c>AND COALESCE(TenantId, @UntenantedSentinel) = @TenantId</c> predicate from
/// <c>GetTenantScopedTransportDeliveriesRequest</c>'s SQL and re-running against real SQL Server turned
/// <see cref="TenantAScopedReadOfTenantBsMessage_ReturnsEmpty"/> RED — 1 failed / 3 passed, the unscoped SQL
/// returning tenant B's row instead of nothing, exactly the disclosure this bead reports. The predicate was
/// then restored (confirmed byte-identical) and that earlier suite re-run GREEN, 4/4. The current query
/// also has length and byte-equality guards: removing only the old equality predicate no longer disables
/// confinement. That historical run is not evidence of a mutation against the current query or cases.
/// </para>
/// </remarks>
[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
[Trait("Component", "Core")]
[Trait("Pattern", "Store")]
public sealed class SqlServerTransportDeliveriesTenantScopeShould : IClassFixture<SqlServerOutboxStoreContainerFixture>
{
	private const string TenantA = "tenant-A";
	private const string TenantB = "tenant-B";

	private readonly SqlServerOutboxStoreContainerFixture _fixture;

	public SqlServerTransportDeliveriesTenantScopeShould(SqlServerOutboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	/// <summary>
	/// SAFETY. A caller supplying a different partition's message id receives nothing — the
	/// confinement the deleted <c>TransportDeliveryReadTenantTermShould</c> documented as fixed.
	/// </summary>
	[Theory]
	[InlineData(TenantA, TenantB)]
	[InlineData(TenantA, null)]
	[InlineData(null, TenantA)]
	[InlineData(TenantA, "__untenanted__")]
	[InlineData("__untenanted__", TenantA)]
	[InlineData(TenantA, TenantA + " ")]
	[InlineData(TenantA + " ", TenantA)]
	[InlineData("__untenanted__", "__untenanted__ ")]
	[InlineData("__untenanted__ ", "__untenanted__")]
	public async Task TenantAScopedReadOfTenantBsMessage_ReturnsEmpty(string? readerTenant, string? ownerTenant)
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		const string messageId = "transport-scope-cross-tenant";

		// Staging refuses a padded tenant, so a padded OWNER is planted: staged under a throwaway tenant, then
		// re-stamped on both the message and its delivery rows with the raw client.
		var ownerPadded = ownerTenant is not null && ownerTenant != ownerTenant.Trim();
		var writer = ownerPadded ? $"staging-{Guid.NewGuid():N}" : ownerTenant;
		await StageMultiTransportMessageAsync(store, messageId, writer, "kafka").ConfigureAwait(false);
		if (ownerPadded)
		{
			(await RawPaddedTenant.RetagAsync(_fixture.ConnectionString, "[dbo].[OutboxMessages]", writer!, ownerTenant!)
				.ConfigureAwait(false)).ShouldBe(1);
			(await RawPaddedTenant.RetagAsync(_fixture.ConnectionString, "[dbo].[OutboxMessageTransports]", writer!, ownerTenant!)
				.ConfigureAwait(false)).ShouldBe(1);
		}

		var deliveries = (await store.GetTransportDeliveriesAsync(messageId, readerTenant, CancellationToken.None)
			.ConfigureAwait(false)).ToList();

		deliveries.ShouldBeEmpty(
			"a caller must not receive another partition's delivery records, even when it supplies " +
			"that partition's own message id");
		var own = (await store.GetTransportDeliveriesAsync(messageId, ownerTenant, CancellationToken.None).ConfigureAwait(false))
			.ShouldHaveSingleItem();
		AssertDelivery(own, messageId, "kafka");
		var administrative = (await ((IMultiTransportOutboxStoreAdmin)store).GetAllTenantsTransportDeliveriesAsync(messageId, CancellationToken.None)
			.ConfigureAwait(false)).ShouldHaveSingleItem();
		AssertDelivery(administrative, messageId, "kafka");
	}

	/// <summary>
	/// LIVENESS. A caller that supplies its OWN message id and partition still receives its rows. This
	/// focused control complements the own-read witness in each foreign-read case above.
	/// </summary>
	[Theory]
	[InlineData(TenantA)]
	[InlineData(null)]
	[InlineData("__untenanted__")]
	public async Task TenantAScopedReadOfTenantAsOwnMessage_ReturnsDeliveries(string? owningTenant)
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		const string messageId = "transport-scope-own-tenant";

		await StageMultiTransportMessageAsync(store, messageId, owningTenant, "kafka").ConfigureAwait(false);

		var deliveries = (await store.GetTransportDeliveriesAsync(messageId, owningTenant, CancellationToken.None)
			.ConfigureAwait(false)).ToList();

		deliveries.ShouldHaveSingleItem();
		AssertDelivery(deliveries[0], messageId, "kafka");
	}

	/// <summary>
	/// DRAIN ARM. The estate-wide admin operation returns rows for a tenanted message with no tenant argument
	/// at all — proving the split did not just re-break the delivery drain the original bug (<c>76ae75e93</c>
	/// -class regression) fixed. Exercised for ordinary and untenanted partitions to show it is not confined
	/// to one of them.
	/// </summary>
	[Theory]
	[InlineData(TenantA)]
	[InlineData(TenantB)]
	[InlineData(null)]
	[InlineData("__untenanted__")]
	public async Task EstateWideAdminRead_ReturnsDeliveries_ForEveryTenant(string? owningTenant)
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var admin = (IMultiTransportOutboxStoreAdmin)store;
		var messageId = $"transport-scope-drain-{owningTenant}";

		await StageMultiTransportMessageAsync(store, messageId, owningTenant, "rabbitmq").ConfigureAwait(false);

		var deliveries = (await admin.GetAllTenantsTransportDeliveriesAsync(messageId, CancellationToken.None)
			.ConfigureAwait(false)).ToList();

		deliveries.ShouldHaveSingleItem(
			$"the estate-wide drain read must return {owningTenant}'s delivery with no tenant argument supplied");
		AssertDelivery(deliveries[0], messageId, "rabbitmq");
	}

	private static void AssertDelivery(OutboundMessageTransport delivery, string messageId, string transportName)
	{
		delivery.MessageId.ShouldBe(messageId);
		delivery.TransportName.ShouldBe(transportName);
		delivery.Destination.ShouldBe("d");
	}

	private static async Task StageMultiTransportMessageAsync(
		IMultiTransportOutboxStore store, string messageId, string? tenantId, string transportName)
	{
		var message = new OutboundMessage
		{
			Id = messageId,
			MessageType = "T",
			Payload = [1],
			Destination = "dest",
			TenantId = tenantId,
			IsMultiTransport = true,
		};
		var transports = new[] { new OutboundMessageTransport(messageId, transportName) { Destination = "d" } };

		await store.StageMessageWithTransportsAsync(message, transports, CancellationToken.None).ConfigureAwait(false);
	}

	private async Task<SqlServerOutboxStore> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available — real-infra transport-delivery tenant-scope lock is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var options = new SqlServerOutboxOptions { ConnectionString = _fixture.ConnectionString };
		return new SqlServerOutboxStore(
			() => new SqlConnection(_fixture.ConnectionString),
			options,
			payloadSerializer: null,
			NullLogger<SqlServerOutboxStore>.Instance);
	}
}
