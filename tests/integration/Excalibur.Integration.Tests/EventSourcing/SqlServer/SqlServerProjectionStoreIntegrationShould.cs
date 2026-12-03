// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using Tests.Shared.Fixtures;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Integration.Tests.Data;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

using Testcontainers.MsSql;

namespace Excalibur.Integration.Tests.EventSourcing.SqlServer;

/// <summary>
/// Integration tests for <see cref="SqlServerProjectionStore{TProjection}"/> using real SQL Server via TestContainers.
/// Tests projection CRUD operations, querying, filtering, and pagination.
/// </summary>
/// <remarks>
/// Sprint 175 - Provider Testing Epic Phase 1.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
[Trait("Component", "EventSourcing")]
[SuppressMessage("Design", "CA1506", Justification = "Integration test requires multiple dependencies for proper setup")]
public sealed class SqlServerProjectionStoreIntegrationShould : IAsyncLifetime
{
	private MsSqlContainer? _container;
	private string? _connectionString;
	private readonly RequiredContainer _requiredContainer = new("SQL Server (Docker)");

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task KeepTrailingSpaceTenantProjectionRowsIndependent()
	{
		_requiredContainer.Require();
		var store = CreateProjectionStore();
		var id = Guid.NewGuid().ToString("N");
		var padded = TestTenantId + " ";

		// The padded sibling is planted by raw SQL, because no door admits a padded identifier any more: a store
		// can no longer be constructed at one, so it can no longer write one. Such a row is still reachable in a
		// database (an earlier version wrote them, a migration, a foreign writer), and SQL Server pads the
		// shorter operand of '=', so TenantId = N'T' is TRUE for a stored N'T '. The length-aware predicate at
		// SqlServerProjectionStore.cs:64 is what keeps the two apart, and this arm is what detects its removal.
		await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = "theirs" }, CancellationToken.None);
		(await RawPaddedTenant.RetagAsync(_connectionString!, "dbo.OrderSummary", TestTenantId, padded, "Id = @v", id))
			.ShouldBe(1, "the row to be re-tagged as the padded tenant's must exist, or the arm proves nothing");

		// SAFETY: the padded row is not this tenant's, though '=' alone would match it.
		(await store.GetByIdAsync(id, CancellationToken.None)).ShouldBeNull();

		// LIVENESS: this tenant still writes and reads its own row at the same id, and the padded row is untouched.
		await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = "mine" }, CancellationToken.None);
		(await store.GetByIdAsync(id, CancellationToken.None)).ShouldNotBeNull().CustomerName.ShouldBe("mine");
		(await RawPaddedTenant.CountAsync(_connectionString!, "dbo.OrderSummary", padded, "Id = @v", id)).ShouldBe(1);

		// A delete scoped to this tenant must not reach the padded sibling either.
		await store.DeleteAsync(id, CancellationToken.None);
		(await store.GetByIdAsync(id, CancellationToken.None)).ShouldBeNull();
		(await RawPaddedTenant.CountAsync(_connectionString!, "dbo.OrderSummary", padded, "Id = @v", id)).ShouldBe(1);

		// And the padded identifier is refused at the door, so the state above cannot be produced through the API.
		var paddedStore = new SqlServerProjectionStore<OrderSummary>(_connectionString!,
			NullLogger<SqlServerProjectionStore<OrderSummary>>.Instance,
			new FixedTenantContext(padded), tableName: "OrderSummary");
		_ = await Should.ThrowAsync<ArgumentException>(
			() => paddedStore.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = "refused" }, CancellationToken.None));
	}

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new MsSqlBuilder()
				.WithBoundedMemory()
				.WithImage(TestContainerImages.SqlServer2022)
				.Build();

			await _container.StartAsync().ConfigureAwait(false);
			_connectionString = _container.GetConnectionString();
			_requiredContainer.MarkStarted();

			await InitializeDatabaseAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			throw _requiredContainer.Failed(ex);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_container != null)
		{
			try
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				await _container.DisposeAsync().AsTask().WaitAsync(cts.Token).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Container cleanup failed: {ex.Message}");
			}
		}
	}

	/// <summary>
	/// Verifies that a projection can be upserted and retrieved by ID.
	/// </summary>
	[Fact]
	public async Task UpsertAndGetProjectionById()
	{
		_requiredContainer.Require();

		var store = CreateProjectionStore();
		var id = Guid.NewGuid().ToString();
		var projection = new OrderSummary { OrderId = id, CustomerName = "Alice", TotalAmount = 99.99m, Status = "Active" };

		await store.UpsertAsync(id, projection, CancellationToken.None);

		var loaded = await store.GetByIdAsync(id, CancellationToken.None);

		_ = loaded.ShouldNotBeNull();
		loaded.OrderId.ShouldBe(id);
		loaded.CustomerName.ShouldBe("Alice");
		loaded.TotalAmount.ShouldBe(99.99m);
		loaded.Status.ShouldBe("Active");
	}

	/// <summary>
	/// Verifies that getting a non-existent projection returns null.
	/// </summary>
	[Fact]
	public async Task ReturnNullForNonExistentProjection()
	{
		_requiredContainer.Require();

		var store = CreateProjectionStore();

		var loaded = await store.GetByIdAsync(Guid.NewGuid().ToString(), CancellationToken.None);

		loaded.ShouldBeNull();
	}

	/// <summary>
	/// Verifies that upserting an existing projection updates the data.
	/// </summary>
	[Fact]
	public async Task UpdateExistingProjectionOnUpsert()
	{
		_requiredContainer.Require();

		var store = CreateProjectionStore();
		var id = Guid.NewGuid().ToString();

		var original = new OrderSummary { OrderId = id, CustomerName = "Alice", TotalAmount = 50.00m, Status = "Pending" };
		await store.UpsertAsync(id, original, CancellationToken.None);

		var updated = new OrderSummary { OrderId = id, CustomerName = "Alice", TotalAmount = 75.00m, Status = "Shipped" };
		await store.UpsertAsync(id, updated, CancellationToken.None);

		var loaded = await store.GetByIdAsync(id, CancellationToken.None);

		_ = loaded.ShouldNotBeNull();
		loaded.TotalAmount.ShouldBe(75.00m);
		loaded.Status.ShouldBe("Shipped");
	}

	/// <summary>
	/// Verifies that deleting a projection removes it from the store.
	/// </summary>
	[Fact]
	public async Task DeleteProjectionById()
	{
		_requiredContainer.Require();

		var store = CreateProjectionStore();
		var id = Guid.NewGuid().ToString();

		await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = "Bob", TotalAmount = 10.00m, Status = "Active" }, CancellationToken.None);

		await store.DeleteAsync(id, CancellationToken.None);

		var loaded = await store.GetByIdAsync(id, CancellationToken.None);
		loaded.ShouldBeNull();
	}

	/// <summary>
	/// Verifies that deleting a non-existent projection does not throw (idempotent).
	/// </summary>
	[Fact]
	public async Task NotThrowWhenDeletingNonExistentProjection()
	{
		_requiredContainer.Require();

		var store = CreateProjectionStore();

		// Should not throw
		await store.DeleteAsync(Guid.NewGuid().ToString(), CancellationToken.None);
	}

	/// <summary>
	/// Verifies that querying with no filters returns all projections.
	/// </summary>
	[Fact]
	public async Task QueryAllProjectionsWithNoFilter()
	{
		_requiredContainer.Require();

		await ClearAllProjectionsAsync();

		var store = CreateProjectionStore();

		for (int i = 0; i < 3; i++)
		{
			var id = Guid.NewGuid().ToString();
			await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = $"Customer{i}", TotalAmount = i * 10m, Status = "Active" }, CancellationToken.None);
		}

		var results = await store.QueryAsync(null, null, CancellationToken.None);

		results.Count.ShouldBe(3);
	}

	/// <summary>
	/// Verifies that counting projections returns the correct count.
	/// </summary>
	[Fact]
	public async Task CountProjectionsCorrectly()
	{
		_requiredContainer.Require();

		await ClearAllProjectionsAsync();

		var store = CreateProjectionStore();

		for (int i = 0; i < 5; i++)
		{
			var id = Guid.NewGuid().ToString();
			await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = $"Customer{i}", TotalAmount = i * 10m, Status = "Active" }, CancellationToken.None);
		}

		var count = await store.CountAsync(null, CancellationToken.None);

		count.ShouldBe(5);
	}

	/// <summary>
	/// Verifies that pagination with Skip and Take works correctly.
	/// </summary>
	[Fact]
	public async Task SupportPaginationWithSkipAndTake()
	{
		_requiredContainer.Require();

		await ClearAllProjectionsAsync();

		var store = CreateProjectionStore();

		for (int i = 0; i < 10; i++)
		{
			var id = $"order-{i:D3}";
			await store.UpsertAsync(id, new OrderSummary { OrderId = id, CustomerName = $"Customer{i}", TotalAmount = i * 10m, Status = "Active" }, CancellationToken.None);
		}

		var page = await store.QueryAsync(
			null,
			new QueryOptions(Skip: 3, Take: 4),
			CancellationToken.None);

		page.Count.ShouldBe(4);
	}

	/// <summary>
	/// Verifies that querying with equality filter returns matching projections.
	/// </summary>
	[Fact]
	public async Task QueryWithEqualityFilter()
	{
		_requiredContainer.Require();

		await ClearAllProjectionsAsync();

		var store = CreateProjectionStore();

		var id1 = Guid.NewGuid().ToString();
		var id2 = Guid.NewGuid().ToString();
		var id3 = Guid.NewGuid().ToString();

		await store.UpsertAsync(id1, new OrderSummary { OrderId = id1, CustomerName = "Alice", TotalAmount = 50m, Status = "Active" }, CancellationToken.None);
		await store.UpsertAsync(id2, new OrderSummary { OrderId = id2, CustomerName = "Bob", TotalAmount = 75m, Status = "Shipped" }, CancellationToken.None);
		await store.UpsertAsync(id3, new OrderSummary { OrderId = id3, CustomerName = "Carol", TotalAmount = 25m, Status = "Active" }, CancellationToken.None);

		var filters = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["Status"] = "Active"
		};

		var results = await store.QueryAsync(filters, null, CancellationToken.None);

		results.Count.ShouldBe(2);
		results.ShouldAllBe(r => r.Status == "Active");
	}

	/// <summary>
	/// Verifies that counting with a filter returns the correct count.
	/// </summary>
	[Fact]
	public async Task CountWithFilter()
	{
		_requiredContainer.Require();

		await ClearAllProjectionsAsync();

		var store = CreateProjectionStore();

		var id1 = Guid.NewGuid().ToString();
		var id2 = Guid.NewGuid().ToString();
		var id3 = Guid.NewGuid().ToString();

		await store.UpsertAsync(id1, new OrderSummary { OrderId = id1, CustomerName = "Alice", TotalAmount = 50m, Status = "Active" }, CancellationToken.None);
		await store.UpsertAsync(id2, new OrderSummary { OrderId = id2, CustomerName = "Bob", TotalAmount = 75m, Status = "Shipped" }, CancellationToken.None);
		await store.UpsertAsync(id3, new OrderSummary { OrderId = id3, CustomerName = "Carol", TotalAmount = 25m, Status = "Active" }, CancellationToken.None);

		var filters = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["Status"] = "Shipped"
		};

		var count = await store.CountAsync(filters, CancellationToken.None);

		count.ShouldBe(1);
	}

	private SqlServerProjectionStore<OrderSummary> CreateProjectionStore()
	{
		var logger = NullLogger<SqlServerProjectionStore<OrderSummary>>.Instance;
		// The store has no unscoped mode: it throws TenantRequiredException rather than degrading to an
		// unscoped query. Constructing it without a tenant context is what failed every test here.
		return new SqlServerProjectionStore<OrderSummary>(
			_connectionString!, logger, new FixedTenantContext(TestTenantId), tableName: "OrderSummary");
	}

	private const string TestTenantId = "projection-integration-tests";

	private sealed class FixedTenantContext(string? tenantId) : Excalibur.Dispatch.ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => TenantId is not null;
	}

	private async Task ClearAllProjectionsAsync()
	{
		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand("DELETE FROM [OrderSummary]", connection);
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	private async Task InitializeDatabaseAsync()
	{
		// THE SHIPPED SCRIPT, not a local copy. Three test files each carried their own hand-written
		// CREATE TABLE, and they had already drifted -- this one declared Id as NVARCHAR(255) where its
		// sibling declared NVARCHAR(450). A store whose columns changed without every copy changing
		// would still pass here and fail on a consumer's database, which is the one place no gate of
		// ours can see. Emitting it from the store's own schema makes this arm the binding.
		var createTableSql = SqlServerProjectionSchema.CreateTableScript("OrderSummary");

		Console.WriteLine($"Connection string: {_connectionString}");

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		Console.WriteLine("Database connection opened successfully");

		// CA2100: the text is provider-generated DDL from a compile-time constant table name, and
		// CreateTableScript refuses an identifier that is not letters, digits or underscores for exactly
		// this reason. It fires only because the script stopped being a const -- which is the point of
		// the change, since the const copies are what drifted.
#pragma warning disable CA2100
		await using var command = new SqlCommand(createTableSql, connection);
#pragma warning restore CA2100
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		Console.WriteLine("OrderSummary table created successfully");
	}

	/// <summary>
	/// Test projection type representing an order summary.
	/// </summary>
	private sealed class OrderSummary
	{
		public string OrderId { get; set; } = string.Empty;
		public string CustomerName { get; set; } = string.Empty;
		public decimal TotalAmount { get; set; }
		public string Status { get; set; } = string.Empty;
	}
}
