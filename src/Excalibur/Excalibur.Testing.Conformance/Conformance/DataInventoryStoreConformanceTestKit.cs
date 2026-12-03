// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


#pragma warning disable IDE0270 // Null check can be simplified

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for IDataInventoryStore conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// Inherit from this class and implement <see cref="CreateStore"/> to verify that
/// your data inventory store implementation conforms to the IDataInventoryStore contract.
/// </para>
/// <para>
/// The test kit verifies core data inventory store operations including registration save/remove/query,
/// discovered locations save/query, data map generation, and multi-tenant isolation.
/// </para>
/// <para>
/// <strong>COMPLIANCE-CRITICAL:</strong> IDataInventoryStore implements GDPR RoPA (Records of Processing Activities)
/// per Article 30 which tracks:
/// <list type="bullet">
/// <item><description><c>SaveRegistrationAsync</c> UPSERTS by TableName:FieldName key (does NOT throw on duplicate)</description></item>
/// <item><description><c>SaveRegistrationAsync</c> THROWS ArgumentNullException on null registration</description></item>
/// <item><description><c>RecordDiscoveredLocationAsync</c> THROWS ArgumentNullException on null location</description></item>
/// <item><description><c>RecordDiscoveredLocationAsync</c> THROWS ArgumentException on null/whitespace dataSubjectId</description></item>
/// <item><description><c>RecordDiscoveredLocationAsync</c> deduplicates by TableName+FieldName+RecordId</description></item>
/// <item><description><c>GetDataMapEntriesAsync</c> merges registrations with discovered locations</description></item>
/// </list>
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // The kit resolves the store from a container built by the store's own registration
/// // extension, so every arm runs against the object a consumer actually gets -- including
/// // the ambient ITenantContext the extension registers. Constructing the store by hand
/// // certifies an instance you assembled rather than the one your registration produces.
/// public class SqlServerDataInventoryStoreConformanceTests : DataInventoryStoreConformanceTestKit
/// {
///     private readonly ServiceProvider _provider;
/// 
///     public SqlServerDataInventoryStoreConformanceTests(SqlServerFixture fixture) =&gt;
///         _provider = new ServiceCollection()
///             .AddLogging()
///             .AddSqlServerDataInventoryStore(o =&gt;
///             {
///                 o.ConnectionString = fixture.ConnectionString;
///                 o.AutoCreateSchema = true;
///             })
///             .BuildServiceProvider();
/// 
///     protected override IDataInventoryStore CreateStore() =&gt;
///         _provider.GetRequiredService&lt;IDataInventoryStore&gt;();
/// 
///     // Enter the ambient tenant the tenancy arms operate under. The store must resolve its
///     // ITenantContext from ambient state for this to be observable -- AddMultiTenancy()
///     // registers that context. Return null instead only if the store cannot be multi-tenant.
///     protected override IDisposable? EnterTenant(string tenantId) =&gt;
///         TenantContextHolder.BeginScope(tenantId);
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
public abstract class DataInventoryStoreConformanceTestKit : ConformanceTestKit
{
	/// <summary>
	/// Creates a fresh data inventory store instance for testing.
	/// </summary>
	/// <returns>An IDataInventoryStore implementation to test.</returns>
	protected abstract IDataInventoryStore CreateStore();

	/// <summary>
	/// Enters an ambient tenant scope for the duration of the returned handle, so that saves and reads
	/// performed inside it are attributed to <paramref name="tenantId"/>.
	/// </summary>
	/// <param name="tenantId">The tenant term to make current.</param>
	/// <returns>
	/// A handle that restores the previous scope when disposed, or <see langword="null"/> if this store
	/// cannot be multi-tenant. Returning <see langword="null"/> causes the tenant arms to self-skip.
	/// </returns>
	/// <remarks>
	/// <para>
	/// Tenancy is a property of ambient context, not of any argument a caller supplies, so a store's
	/// isolation cannot be observed without a way to change that context. A conformance arm that saves
	/// several registrations under one ambient scope and then reads them back is asserting on the
	/// fixture's own naming rather than on tenancy — it can neither detect a leak nor prove isolation.
	/// This member is what makes the property observable, and therefore assertable.
	/// </para>
	/// <para>
	/// This is deliberately abstract rather than defaulting to <see langword="null"/>. A default would
	/// make skipping the path of least resistance: a multi-tenant store whose author never implemented
	/// the seam would silently skip the arms that check its isolation, and would be indistinguishable
	/// from a single-tenant store that legitimately cannot express the property. Declining is a decision
	/// this kit requires you to state, not one it makes on your behalf.
	/// </para>
	/// </remarks>
	protected abstract IDisposable? EnterTenant(string tenantId);

	/// <summary>
	/// Optional cleanup after each test.
	/// </summary>
	/// <returns>A task representing the cleanup operation.</returns>
	protected virtual Task CleanupAsync() => Task.CompletedTask;

	/// <summary>
	/// Creates a test data location registration with the given parameters.
	/// </summary>
	/// <param name="tableName">The table name. Default is "TestTable".</param>
	/// <param name="fieldName">The field name. Default is "TestField".</param>
	/// <param name="dataCategory">The data category. Default is "ContactInfo".</param>
	/// <param name="idType">The ID type. Default is UserId.</param>
	/// <param name="tenantIdColumn">Optional tenant ID column for multi-tenant.</param>
	/// <param name="description">Optional description.</param>
	/// <returns>A test data location registration.</returns>
	protected virtual DataLocationRegistration CreateRegistration(
		string tableName = "TestTable",
		string fieldName = "TestField",
		string dataCategory = "ContactInfo",
		DataSubjectIdType idType = DataSubjectIdType.UserId,
		string? tenantIdColumn = null,
		string? description = null) =>
		new()
		{
			TableName = tableName,
			FieldName = fieldName,
			DataCategory = dataCategory,
			DataSubjectIdColumn = "UserId",
			IdType = idType,
			KeyIdColumn = "KeyId",
			TenantIdColumn = tenantIdColumn,
			Description = description ?? $"Test registration for {tableName}.{fieldName}"
		};

	/// <summary>
	/// Creates a test data location with the given parameters.
	/// </summary>
	/// <param name="tableName">The table name. Default is "TestTable".</param>
	/// <param name="fieldName">The field name. Default is "TestField".</param>
	/// <param name="dataCategory">The data category. Default is "ContactInfo".</param>
	/// <param name="recordId">Optional record ID. If not provided, a new GUID is generated.</param>
	/// <param name="keyId">Optional key ID. If not provided, a new GUID is generated.</param>
	/// <param name="isAutoDiscovered">Whether this is auto-discovered. Default is true.</param>
	/// <returns>A test data location.</returns>
	protected virtual DataLocation CreateLocation(
		string tableName = "TestTable",
		string fieldName = "TestField",
		string dataCategory = "ContactInfo",
		string? recordId = null,
		string? keyId = null,
		bool isAutoDiscovered = true) =>
		new()
		{
			TableName = tableName,
			FieldName = fieldName,
			DataCategory = dataCategory,
			RecordId = recordId ?? Guid.NewGuid().ToString("N"),
			KeyId = keyId ?? Guid.NewGuid().ToString("N"),
			IsAutoDiscovered = isAutoDiscovered
		};

	/// <summary>
	/// Generates a unique data subject ID for testing.
	/// </summary>
	/// <returns>A unique data subject ID.</returns>
	protected virtual string GenerateDataSubjectId() => $"user-{Guid.NewGuid():N}";

	/// <summary>
	/// Resolves the <see cref="IDataInventoryQueryStore"/> sub-interface from a store via GetService.
	/// </summary>
	private static IDataInventoryQueryStore GetQueryStore(IDataInventoryStore store) =>
		(IDataInventoryQueryStore?)store.GetService(typeof(IDataInventoryQueryStore))
		?? throw new TestFixtureAssertionException("Store does not implement IDataInventoryQueryStore via GetService.");

	#region Registration Save Tests

	/// <summary>
	/// Verifies that SaveRegistrationAsync persists a registration retrievable via GetAllRegistrationsAsync.
	/// </summary>
	public virtual async Task SaveRegistrationAsync_ShouldPersistRegistration()
	{
		// Arrange
		var store = CreateStore();
		var registration = CreateRegistration();

		try
		{
			// Act
			await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);
			var allRegistrations = await store.GetAllRegistrationsAsync(CancellationToken.None).ConfigureAwait(false);

			// Assert
			var found = allRegistrations.FirstOrDefault(r =>
				r.TableName == registration.TableName &&
				r.FieldName == registration.FieldName);

			if (found is null)
			{
				throw new TestFixtureAssertionException(
					"SaveRegistrationAsync should persist registration retrievable via GetAllRegistrationsAsync");
			}

			if (found.DataCategory != registration.DataCategory ||
				found.IdType != registration.IdType ||
				found.Description != registration.Description)
			{
				throw new TestFixtureAssertionException(
					"SaveRegistrationAsync should persist all registration properties correctly");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that SaveRegistrationAsync upserts (replaces) on duplicate TableName:FieldName key.
	/// </summary>
	public virtual async Task SaveRegistrationAsync_DuplicateKey_ShouldUpsert()
	{
		// Arrange
		var store = CreateStore();
		var original = CreateRegistration(description: "Original description");
		var updated = CreateRegistration(description: "Updated description");

		try
		{
			// Act
			await store.SaveRegistrationAsync(original, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(updated, CancellationToken.None).ConfigureAwait(false);

			var allRegistrations = await store.GetAllRegistrationsAsync(CancellationToken.None).ConfigureAwait(false);

			// Assert
			var matching = allRegistrations.Where(r =>
				r.TableName == original.TableName &&
				r.FieldName == original.FieldName).ToList();

			if (matching.Count != 1)
			{
				throw new TestFixtureAssertionException(
					$"SaveRegistrationAsync should upsert on duplicate key. Expected 1 registration but found {matching.Count}");
			}

			if (matching[0].Description != "Updated description")
			{
				throw new TestFixtureAssertionException(
					"SaveRegistrationAsync should replace existing registration with updated values");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that SaveRegistrationAsync throws ArgumentNullException on null registration.
	/// </summary>
	public virtual async Task SaveRegistrationAsync_NullRegistration_ShouldThrowArgumentNullException()
	{
		// Arrange
		var store = CreateStore();

		try
		{
			// Act & Assert
			var threw = false;
			try
			{
				await store.SaveRegistrationAsync(null!, CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentNullException)
			{
				threw = true;
			}

			if (!threw)
			{
				throw new TestFixtureAssertionException(
					"SaveRegistrationAsync should throw ArgumentNullException on null registration");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Registration Remove Tests

	/// <summary>
	/// Verifies that RemoveRegistrationAsync returns true when removing an existing registration.
	/// </summary>
	public virtual async Task RemoveRegistrationAsync_ExistingRegistration_ShouldReturnTrue()
	{
		// Arrange
		var store = CreateStore();
		var registration = CreateRegistration();

		try
		{
			await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);

			// Act
			var result = await store.RemoveRegistrationAsync(
				registration.TableName,
				registration.FieldName,
				CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (!result)
			{
				throw new TestFixtureAssertionException(
					"RemoveRegistrationAsync should return true when removing an existing registration");
			}

			var allRegistrations = await store.GetAllRegistrationsAsync(CancellationToken.None).ConfigureAwait(false);
			var found = allRegistrations.FirstOrDefault(r =>
				r.TableName == registration.TableName &&
				r.FieldName == registration.FieldName);

			if (found is not null)
			{
				throw new TestFixtureAssertionException(
					"RemoveRegistrationAsync should remove the registration from the store");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that RemoveRegistrationAsync returns false when registration does not exist.
	/// </summary>
	public virtual async Task RemoveRegistrationAsync_NonExistent_ShouldReturnFalse()
	{
		// Arrange
		var store = CreateStore();

		try
		{
			// Act
			var result = await store.RemoveRegistrationAsync(
				"NonExistentTable",
				"NonExistentField",
				CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (result)
			{
				throw new TestFixtureAssertionException(
					"RemoveRegistrationAsync should return false when registration does not exist");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Registration Query Tests

	/// <summary>
	/// Verifies that GetAllRegistrationsAsync returns all registrations.
	/// </summary>
	public virtual async Task GetAllRegistrationsAsync_ShouldReturnAllRegistrations()
	{
		// Arrange
		var store = CreateStore();
		var reg1 = CreateRegistration("Table1", "Field1");
		var reg2 = CreateRegistration("Table2", "Field2");
		var reg3 = CreateRegistration("Table3", "Field3");

		try
		{
			await store.SaveRegistrationAsync(reg1, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(reg2, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(reg3, CancellationToken.None).ConfigureAwait(false);

			// Act
			var allRegistrations = await store.GetAllRegistrationsAsync(CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (allRegistrations.Count < 3)
			{
				throw new TestFixtureAssertionException(
					$"GetAllRegistrationsAsync should return all registrations. Expected at least 3 but got {allRegistrations.Count}");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that FindRegistrationsForDataSubjectAsync filters by IdType.
	/// </summary>
	/// <remarks>
	/// THIS ARM ASSERTS IDTYPE FILTERING ONLY, AND ITS NAME SAYS SO. It was previously called
	/// <c>..._ShouldFilterByIdTypeAndTenant</c> while passing <see langword="null" /> as the tenant
	/// argument at every call site, so nothing tenant-related was ever filtered or asserted; the
	/// tenant-columned row it seeded was scenery. A name is the one place a coverage audit does not
	/// re-check — a reader greps the arm list, sees "AndTenant", and marks tenancy covered. That is
	/// the same census-by-name failure as keying a population off a filename, except the misleading
	/// token here is a TEST NAME.
	///
	/// Tenant isolation is asserted by
	/// <see cref="FindRegistrationsForDataSubjectAsync_WithTenantFilter_ShouldFilterCorrectly" />,
	/// which carries the real SAFETY and LIVENESS arms. Do not re-assert tenancy here: one arm, one
	/// property, so a failure names its own cause.
	/// </remarks>
	public virtual async Task FindRegistrationsForDataSubjectAsync_ShouldFilterByIdType()
	{
		// Arrange
		var store = CreateStore();
		var userIdReg = CreateRegistration("UserTable", "UserField", idType: DataSubjectIdType.UserId);
		var emailReg = CreateRegistration("EmailTable", "EmailField", idType: DataSubjectIdType.Email);
		var secondUserIdReg = CreateRegistration("SecondUserTable", "SecondUserField", idType: DataSubjectIdType.UserId);

		try
		{
			await store.SaveRegistrationAsync(userIdReg, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(emailReg, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(secondUserIdReg, CancellationToken.None).ConfigureAwait(false);

			// Act - Filter by UserId type only
			var userIdResults = await GetQueryStore(store).FindRegistrationsForDataSubjectAsync(
				"test-user",
				DataSubjectIdType.UserId,
				null,
				CancellationToken.None).ConfigureAwait(false);

			// SAFETY -- no registration of a different IdType may come back.
			if (userIdResults.Any(r => r.IdType != DataSubjectIdType.UserId))
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync should filter by IdType, but returned a registration "
					+ "whose IdType is not UserId: "
					+ string.Join(", ", userIdResults.Where(r => r.IdType != DataSubjectIdType.UserId)
						.Select(r => $"{r.TableName}.{r.FieldName}({r.IdType})")));
			}

			// LIVENESS -- paired with the safety arm above and NOT optional. The safety assertion is an
			// Any() over the result set, so it is fully satisfied by a store that returns NOTHING: a
			// filter that discards everything discloses no wrong IdType because it discloses nothing.
			// Both UserId registrations must actually come back.
			if (!userIdResults.Any(r => r.TableName == "UserTable")
				|| !userIdResults.Any(r => r.TableName == "SecondUserTable"))
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync filtered to UserId did not return both UserId "
					+ "registrations. A store that answers nothing is not filtering, it is broken. Expected "
					+ "UserTable and SecondUserTable; got: "
					+ (userIdResults.Count == 0
						? "(empty)"
						: string.Join(", ", userIdResults.Select(r => r.TableName))));
			}

			// Act - Filter by Email type
			var emailResults = await GetQueryStore(store).FindRegistrationsForDataSubjectAsync(
				"test@example.com",
				DataSubjectIdType.Email,
				null,
				CancellationToken.None).ConfigureAwait(false);

			// SAFETY -- the UserId registrations must not appear in an Email-scoped read.
			if (emailResults.Any(r => r.IdType != DataSubjectIdType.Email))
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync should only return registrations matching the IdType, "
					+ "but an Email-scoped read returned: "
					+ string.Join(", ", emailResults.Where(r => r.IdType != DataSubjectIdType.Email)
						.Select(r => $"{r.TableName}.{r.FieldName}({r.IdType})")));
			}

			// LIVENESS -- same reasoning as above; an empty result satisfies the safety arm vacuously.
			if (!emailResults.Any(r => r.TableName == "EmailTable"))
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync filtered to Email did not return the Email "
					+ "registration. Got: "
					+ (emailResults.Count == 0 ? "(empty)" : string.Join(", ", emailResults.Select(r => r.TableName))));
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Discovered Locations Save Tests

	/// <summary>
	/// Verifies that RecordDiscoveredLocationAsync persists location retrievable via GetDiscoveredLocationsAsync.
	/// </summary>
	public virtual async Task RecordDiscoveredLocationAsync_ShouldPersistLocation()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId = GenerateDataSubjectId();
		var location = CreateLocation();

		try
		{
			// Act
			await store.RecordDiscoveredLocationAsync(location, dataSubjectId, CancellationToken.None).ConfigureAwait(false);
			var locations = await GetQueryStore(store).GetDiscoveredLocationsAsync(dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var found = locations.FirstOrDefault(l =>
				l.TableName == location.TableName &&
				l.FieldName == location.FieldName &&
				l.RecordId == location.RecordId);

			if (found is null)
			{
				throw new TestFixtureAssertionException(
					"RecordDiscoveredLocationAsync should persist location retrievable via GetDiscoveredLocationsAsync");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that RecordDiscoveredLocationAsync throws ArgumentNullException on null location.
	/// </summary>
	public virtual async Task RecordDiscoveredLocationAsync_NullLocation_ShouldThrowArgumentNullException()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId = GenerateDataSubjectId();

		try
		{
			// Act & Assert
			var threw = false;
			try
			{
				await store.RecordDiscoveredLocationAsync(null!, dataSubjectId, CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentNullException)
			{
				threw = true;
			}

			if (!threw)
			{
				throw new TestFixtureAssertionException(
					"RecordDiscoveredLocationAsync should throw ArgumentNullException on null location");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that RecordDiscoveredLocationAsync throws ArgumentException on null/whitespace dataSubjectId.
	/// </summary>
	public virtual async Task RecordDiscoveredLocationAsync_NullDataSubjectId_ShouldThrowArgumentException()
	{
		// Arrange
		var store = CreateStore();
		var location = CreateLocation();

		try
		{
			// Act & Assert - null
			var threwOnNull = false;
			try
			{
				await store.RecordDiscoveredLocationAsync(location, null!, CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentException)
			{
				threwOnNull = true;
			}

			if (!threwOnNull)
			{
				throw new TestFixtureAssertionException(
					"RecordDiscoveredLocationAsync should throw ArgumentException on null dataSubjectId");
			}

			// Act & Assert - whitespace
			var threwOnWhitespace = false;
			try
			{
				await store.RecordDiscoveredLocationAsync(location, "   ", CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentException)
			{
				threwOnWhitespace = true;
			}

			if (!threwOnWhitespace)
			{
				throw new TestFixtureAssertionException(
					"RecordDiscoveredLocationAsync should throw ArgumentException on whitespace dataSubjectId");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that RecordDiscoveredLocationAsync deduplicates by TableName+FieldName+RecordId.
	/// </summary>
	public virtual async Task RecordDiscoveredLocationAsync_DuplicateLocation_ShouldDeduplicate()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId = GenerateDataSubjectId();
		var recordId = Guid.NewGuid().ToString("N");
		var location1 = CreateLocation(recordId: recordId);
		var location2 = CreateLocation(recordId: recordId); // Same TableName, FieldName, RecordId

		try
		{
			// Act
			await store.RecordDiscoveredLocationAsync(location1, dataSubjectId, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(location2, dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			var locations = await GetQueryStore(store).GetDiscoveredLocationsAsync(dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var matching = locations.Where(l =>
				l.TableName == location1.TableName &&
				l.FieldName == location1.FieldName &&
				l.RecordId == recordId).ToList();

			if (matching.Count != 1)
			{
				throw new TestFixtureAssertionException(
					$"RecordDiscoveredLocationAsync should deduplicate by TableName+FieldName+RecordId. Expected 1 but found {matching.Count}");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Discovered Locations Query Tests

	/// <summary>
	/// Verifies that GetDiscoveredLocationsAsync returns locations for an existing subject.
	/// </summary>
	public virtual async Task GetDiscoveredLocationsAsync_ExistingSubject_ShouldReturnLocations()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId = GenerateDataSubjectId();
		var location1 = CreateLocation("Table1", "Field1");
		var location2 = CreateLocation("Table2", "Field2");

		try
		{
			await store.RecordDiscoveredLocationAsync(location1, dataSubjectId, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(location2, dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			// Act
			var locations = await GetQueryStore(store).GetDiscoveredLocationsAsync(dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (locations.Count < 2)
			{
				throw new TestFixtureAssertionException(
					$"GetDiscoveredLocationsAsync should return all locations for subject. Expected at least 2 but got {locations.Count}");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// The data-subject hasher the store under test was constructed with.
	/// </summary>
	/// <remarks>
	/// The erasure path holds only the subject's HASH, so the kit must compute the same hash the store
	/// recorded under. A deriver that does not override this fails the hash-keyed arm loudly rather than
	/// skipping it.
	/// </remarks>
	protected virtual IDataSubjectHasher? DataSubjectHasher => null;

	/// <summary>
	/// Verifies that a location recorded under a subject's raw identifier is found by the subject's HASH,
	/// which is the only form the erasure execution path holds.
	/// </summary>
	public virtual async Task GetDiscoveredLocationsByHashAsync_ShouldFindLocationsRecordedUnderTheRawId()
	{
		var hasher = DataSubjectHasher ?? throw new TestFixtureAssertionException(
			"Override DataSubjectHasher to return the hasher the store under test was constructed with.");
		var store = CreateStore();
		var subject = GenerateDataSubjectId();
		var other = GenerateDataSubjectId();

		try
		{
			await store.RecordDiscoveredLocationAsync(CreateLocation("Customers", "Email"), subject, CancellationToken.None)
				.ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(CreateLocation("Customers", "Phone"), other, CancellationToken.None)
				.ConfigureAwait(false);

			// LIVENESS. The erasure path reads by hash; a miss here leaves the location's key undestroyed.
			var found = await GetQueryStore(store)
				.GetDiscoveredLocationsByHashAsync(hasher.HashDataSubjectId(subject), CancellationToken.None)
				.ConfigureAwait(false);

			if (found.Count != 1 || found[0].FieldName != "Email")
			{
				throw new TestFixtureAssertionException(
					$"A location recorded under the raw id must be found by the subject's hash; got {found.Count}. "
					+ "Erasure holds only the hash, so a miss leaves that location's key undestroyed.");
			}

			// SAFETY. Hashing the hash again (the defect this read replaces) must not find anything.
			var doubleHashed = await GetQueryStore(store)
				.GetDiscoveredLocationsByHashAsync(
					hasher.HashDataSubjectId(hasher.HashDataSubjectId(subject)), CancellationToken.None)
				.ConfigureAwait(false);

			if (doubleHashed.Count != 0)
			{
				throw new TestFixtureAssertionException(
					"A hash-keyed read must compare the supplied hash as-is, not hash it again.");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that GetDiscoveredLocationsAsync returns empty list for non-existent subject.
	/// </summary>
	public virtual async Task GetDiscoveredLocationsAsync_NonExistentSubject_ShouldReturnEmptyList()
	{
		// Arrange
		var store = CreateStore();

		try
		{
			// Act
			var locations = await GetQueryStore(store).GetDiscoveredLocationsAsync("non-existent-subject", CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (locations.Count != 0)
			{
				throw new TestFixtureAssertionException(
					"GetDiscoveredLocationsAsync should return empty list for non-existent subject");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Data Map Tests

	/// <summary>
	/// Verifies that GetDataMapEntriesAsync merges registrations and discovered locations.
	/// </summary>
	public virtual async Task GetDataMapEntriesAsync_ShouldMergeRegistrationsAndDiscovered()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId = GenerateDataSubjectId();

		// Registration-only location
		var regOnly = CreateRegistration("RegOnlyTable", "RegOnlyField");

		// Discovered-only location
		var discOnly = CreateLocation("DiscOnlyTable", "DiscOnlyField");

		try
		{
			await store.SaveRegistrationAsync(regOnly, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(discOnly, dataSubjectId, CancellationToken.None).ConfigureAwait(false);

			// Act
			var entries = await GetQueryStore(store).GetDataMapEntriesAsync(null, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var hasRegistration = entries.Any(e => e.TableName == "RegOnlyTable" && e.FieldName == "RegOnlyField");
			var hasDiscovered = entries.Any(e => e.TableName == "DiscOnlyTable" && e.FieldName == "DiscOnlyField");

			if (!hasRegistration)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should include entries from registrations");
			}

			if (!hasDiscovered)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should include entries from discovered locations");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that GetDataMapEntriesAsync sets IsAutoDiscovered=false for registered locations.
	/// </summary>
	public virtual async Task GetDataMapEntriesAsync_RegistrationsShouldSetIsAutoDiscoveredFalse()
	{
		// Arrange
		var store = CreateStore();
		var registration = CreateRegistration("RegTable", "RegField");

		try
		{
			await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);

			// Act
			var entries = await GetQueryStore(store).GetDataMapEntriesAsync(null, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var entry = entries.FirstOrDefault(e => e.TableName == "RegTable" && e.FieldName == "RegField");

			if (entry is null)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should include registered locations");
			}

			if (entry.IsAutoDiscovered)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should set IsAutoDiscovered=false for registered locations");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that GetDataMapEntriesAsync calculates record count from discovered locations.
	/// </summary>
	public virtual async Task GetDataMapEntriesAsync_ShouldCalculateRecordCount()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId1 = GenerateDataSubjectId();
		var dataSubjectId2 = GenerateDataSubjectId();

		// Save registration first
		var registration = CreateRegistration("CountTable", "CountField");
		await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);

		// Record multiple discovered locations for the same table/field
		var location1 = CreateLocation("CountTable", "CountField", recordId: "record-1");
		var location2 = CreateLocation("CountTable", "CountField", recordId: "record-2");
		var location3 = CreateLocation("CountTable", "CountField", recordId: "record-3");

		try
		{
			await store.RecordDiscoveredLocationAsync(location1, dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(location2, dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(location3, dataSubjectId2, CancellationToken.None).ConfigureAwait(false);

			// Act
			var entries = await GetQueryStore(store).GetDataMapEntriesAsync(null, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var entry = entries.FirstOrDefault(e => e.TableName == "CountTable" && e.FieldName == "CountField");

			if (entry is null)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should include entries for the table/field");
			}

			// A store that cannot count says so with null, which is allowed here. What is not allowed is a
			// NUMBER that is too small -- and the earlier form of this check compared the nullable directly
			// against 3, which a null silently passes because every comparison with null is false.
			if (entry.RecordCount is { } countedRecords && countedRecords < 3)
			{
				throw new TestFixtureAssertionException(
					$"GetDataMapEntriesAsync should calculate record count from discovered locations. Expected at least 3 but got {countedRecords}");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that an entry the store discovered but nobody registered carries a real count or an explicit
	/// absence, never a placeholder.
	/// </summary>
	/// <remarks>
	/// This value is reported in records of processing activity, where a reader takes it for a measurement,
	/// so a placeholder is worse than no answer. The arm fails BOTH ways: a store returning a number other
	/// than the true one fails, and a store that counts the registered entry while returning
	/// <see langword="null"/> for the discovered one fails, because that is a count it could have taken.
	/// </remarks>
	public virtual async Task GetDataMapEntriesAsync_ShouldNotFabricateRecordCountForDiscoveredOnlyEntries()
	{
		// Arrange -- one registered field and one that only discovery knows about, three records each, so
		// the two are comparable and the registered one establishes whether this store counts at all.
		var store = CreateStore();
		var dataSubjectId1 = GenerateDataSubjectId();
		var dataSubjectId2 = GenerateDataSubjectId();

		var registration = CreateRegistration("RegisteredCountTable", "RegisteredCountField");
		await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);

		try
		{
			foreach (var (table, field) in new[]
				{
					("RegisteredCountTable", "RegisteredCountField"),
					("DiscoveredOnlyTable", "DiscoveredOnlyField"),
				})
			{
				await store.RecordDiscoveredLocationAsync(
					CreateLocation(table, field, recordId: "record-1"), dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
				await store.RecordDiscoveredLocationAsync(
					CreateLocation(table, field, recordId: "record-2"), dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
				await store.RecordDiscoveredLocationAsync(
					CreateLocation(table, field, recordId: "record-3"), dataSubjectId2, CancellationToken.None).ConfigureAwait(false);
			}

			// Act
			var entries = await GetQueryStore(store).GetDataMapEntriesAsync(null, CancellationToken.None).ConfigureAwait(false);
			var registered = entries.FirstOrDefault(e => e.TableName == "RegisteredCountTable");
			var discovered = entries.FirstOrDefault(e => e.TableName == "DiscoveredOnlyTable");

			// Assert
			if (registered is null)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync should include an entry for a registered table/field");
			}

			// A store that reports only registered fields emits nothing here, and cannot fabricate a count for
			// a row it never produced. That is a legitimate shape, so it is not a failure.
			if (discovered is null)
			{
				return;
			}

			if (discovered.RecordCount is { } discoveredCount && discoveredCount != 3)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync must not substitute a placeholder for an uncounted entry. Three records "
					+ $"were discovered for this field and the entry reports {discoveredCount}. Report the real count, "
					+ "or null if this store does not count.");
			}

			if (registered.RecordCount.HasValue != discovered.RecordCount.HasValue)
			{
				throw new TestFixtureAssertionException(
					"GetDataMapEntriesAsync reports a count for one entry and not the other, so this store can count "
					+ "and declined to for the discovered-only entry. A store that can count must count.");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that a registration whose table and field names use the full declared column widths round
	/// trips, rather than failing at insert time on a storage-engine key limit.
	/// </summary>
	/// <remarks>
	/// A store whose natural key is also its physical index key can exceed its engine's index-key limit
	/// while still provisioning successfully -- the failure is a property of the DATA, not the schema, so it
	/// survives provisioning and every short-named smoke test and arrives on a real registration. This arm
	/// uses names at the declared widths precisely because the short defaults everywhere else cannot reach
	/// it.
	/// </remarks>
	public virtual async Task SaveRegistrationAsync_ShouldAcceptNamesAtTheDeclaredColumnWidths()
	{
		// Arrange -- 256 characters each, the declared width of TableName and FieldName.
		var store = CreateStore();
		var longTable = new string('T', 256);
		var longField = new string('F', 256);
		var registration = CreateRegistration(longTable, longField);

		try
		{
			// Act
			await store.SaveRegistrationAsync(registration, CancellationToken.None).ConfigureAwait(false);

			// Assert -- it must be readable back, not merely accepted.
			var all = await store.GetAllRegistrationsAsync(CancellationToken.None).ConfigureAwait(false);
			if (!all.Any(r => r.TableName == longTable && r.FieldName == longField))
			{
				throw new TestFixtureAssertionException(
					"A registration using the full declared column widths was accepted but did not read back. "
					+ "Names at the declared width are inside the contract and must round trip.");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

	#region Multi-Tenant Tests

	/// <summary>
	/// Verifies that FindRegistrationsForDataSubjectAsync filters by tenant correctly.
	/// </summary>
	public virtual async Task FindRegistrationsForDataSubjectAsync_WithTenantFilter_ShouldFilterCorrectly()
	{
		// Arrange
		var store = CreateStore();

		// The fixture must be able to establish a tenant. IDataInventoryStore is a tenant-owned
		// contract, so "this store cannot be multi-tenant" is not a state the contract admits and
		// cannot be an accepted reason to pass.
		//
		// This previously RETURNED on a null probe. That is the failure mode the arm exists to prevent,
		// one level up: returning early reports GREEN for the whole case, so the only cross-tenant
		// safety assertion in this kit could be skipped entirely and the run would look identical to
		// one in which it had passed. A skip must be louder than a pass, never quieter.
		using var probe = EnterTenant("TenantA");
		if (probe is null)
		{
			throw new TestFixtureAssertionException(
				"EnterTenant returned null, so the cross-tenant safety arm cannot run. This is a fixture "
				+ "defect, not a passing case: IDataInventoryStore is tenant-owned, and a fixture that "
				+ "cannot establish a tenant cannot demonstrate that registrations are confined to one. "
				+ "Supply a real ambient-tenant scope for this store.");
		}

		probe.Dispose();

		// The tenant term comes from AMBIENT CONTEXT at save time, never from a field on the DTO.
		// TenantIdColumn holds the NAME of a column in the consumer's table and is left null here
		// precisely so that no assertion below can accidentally rest on it.
		var tenantAReg = CreateRegistration("TenantATable", "TenantAField", tenantIdColumn: null);
		var tenantBReg = CreateRegistration("TenantBTable", "TenantBField", tenantIdColumn: null);
		var noTenantReg = CreateRegistration("NoTenantTable", "NoTenantField", tenantIdColumn: null);

		try
		{
			// Each save happens under ITS OWN scope. Without this the three rows land under one tenant,
			// a scoped read correctly returns all three, and the arms below assert on table NAMES rather
			// than on tenancy -- passing a leaking store and failing a correct one.
			using (EnterTenant("TenantA"))
			{
				await store.SaveRegistrationAsync(tenantAReg, CancellationToken.None).ConfigureAwait(false);
			}

			using (EnterTenant("TenantB"))
			{
				await store.SaveRegistrationAsync(tenantBReg, CancellationToken.None).ConfigureAwait(false);
			}

			// Saved with NO tenant scope: an estate-wide registration, which every scope must see.
			await store.SaveRegistrationAsync(noTenantReg, CancellationToken.None).ConfigureAwait(false);

			// Act - read as TenantA. The tenantId ARGUMENT is deliberately still passed and every
			// conforming store ignores it: a caller must not be able to widen the read by omitting it,
			// nor redirect it by naming another tenant.
			using var scope = EnterTenant("TenantA");

			var tenantAResults = await GetQueryStore(store).FindRegistrationsForDataSubjectAsync(
				"test-user",
				DataSubjectIdType.UserId,
				"TenantA",
				CancellationToken.None).ConfigureAwait(false);

			// SAFETY -- the arm this kit was missing, and the reason it certified a cross-tenant leak as
			// conforming. Another tenant's registration MUST NOT come back from a scoped read.
			//
			// Identity is asserted on the registration's OWN identity (table + field), never on
			// TenantIdColumn. TenantIdColumn holds the NAME of a column, not a tenant value, so a
			// predicate written against it tests a naming coincidence rather than isolation -- that
			// confusion is the root of the disclosure this arm failed to catch.
			var leaked = tenantAResults
				.Where(r => r.TableName == "TenantBTable" || r.FieldName == "TenantBField")
				.ToList();

			if (leaked.Count > 0)
			{
				throw new TestFixtureAssertionException(
					"CROSS-TENANT DISCLOSURE: FindRegistrationsForDataSubjectAsync scoped to 'TenantA' returned "
					+ $"{leaked.Count} registration(s) belonging to TenantB. A scoped read must never return another "
					+ "tenant's registrations. Registrations returned: "
					+ string.Join(", ", leaked.Select(r => $"{r.TableName}.{r.FieldName}")));
			}

			// LIVENESS -- paired with the safety arm above and NOT optional. Safety alone is fully
			// satisfied by a store that returns an empty set for every scoped read forever, which is a
			// degenerate implementation that discloses nothing because it answers nothing. The previous
			// arm was additionally an OR (`!hasTenantA && !hasNoTenant`), so it passed when EITHER kind
			// of row came back -- and passed just as happily when TenantB's rows came back alongside them.
			var hasTenantA = tenantAResults.Any(r => r.TableName == "TenantATable");
			var hasNoTenant = tenantAResults.Any(r => r.TableName == "NoTenantTable");

			if (!hasTenantA)
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync scoped to 'TenantA' did not return TenantA's own "
					+ "registration. The scoped read must still answer for the tenant that owns the data -- a store "
					+ "that returns nothing is not isolated, it is broken.");
			}

			if (!hasNoTenant)
			{
				throw new TestFixtureAssertionException(
					"FindRegistrationsForDataSubjectAsync scoped to 'TenantA' did not return the untenanted "
					+ "registration. Untenanted rows are visible to every scope by contract; dropping them silently "
					+ "loses data from the subject-access response.");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that GetDataMapEntriesAsync works with null tenant (returns all entries).
	/// </summary>
	public virtual async Task GetDataMapEntriesAsync_NullTenant_ShouldReturnAllEntries()
	{
		// Arrange
		var store = CreateStore();
		var reg1 = CreateRegistration("AllTable1", "AllField1");
		var reg2 = CreateRegistration("AllTable2", "AllField2");

		try
		{
			await store.SaveRegistrationAsync(reg1, CancellationToken.None).ConfigureAwait(false);
			await store.SaveRegistrationAsync(reg2, CancellationToken.None).ConfigureAwait(false);

			// Act
			var entries = await GetQueryStore(store).GetDataMapEntriesAsync(null, CancellationToken.None).ConfigureAwait(false);

			// Assert
			if (entries.Count < 2)
			{
				throw new TestFixtureAssertionException(
					$"GetDataMapEntriesAsync with null tenant should return all entries. Expected at least 2 but got {entries.Count}");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that locations are isolated per data subject.
	/// </summary>
	public virtual async Task GetDiscoveredLocationsAsync_ShouldIsolateByDataSubject()
	{
		// Arrange
		var store = CreateStore();
		var dataSubjectId1 = GenerateDataSubjectId();
		var dataSubjectId2 = GenerateDataSubjectId();
		var location1 = CreateLocation("Subject1Table", "Subject1Field");
		var location2 = CreateLocation("Subject2Table", "Subject2Field");

		try
		{
			await store.RecordDiscoveredLocationAsync(location1, dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
			await store.RecordDiscoveredLocationAsync(location2, dataSubjectId2, CancellationToken.None).ConfigureAwait(false);

			// Act
			var locations1 = await GetQueryStore(store).GetDiscoveredLocationsAsync(dataSubjectId1, CancellationToken.None).ConfigureAwait(false);
			var locations2 = await GetQueryStore(store).GetDiscoveredLocationsAsync(dataSubjectId2, CancellationToken.None).ConfigureAwait(false);

			// Assert
			var hasSubject2InSubject1 = locations1.Any(l => l.TableName == "Subject2Table");
			var hasSubject1InSubject2 = locations2.Any(l => l.TableName == "Subject1Table");

			if (hasSubject2InSubject1 || hasSubject1InSubject2)
			{
				throw new TestFixtureAssertionException(
					"GetDiscoveredLocationsAsync should isolate locations by data subject");
			}
		}
		finally
		{
			await CleanupAsync().ConfigureAwait(false);
		}
	}

	#endregion

}
