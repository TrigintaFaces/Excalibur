using Excalibur.AuditLogging;

namespace Excalibur.AuditLogging.SqlServer.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class SqlServerAuditStoreShould
{
	[Fact]
	public void Throw_for_null_options()
	{
		Should.Throw<ArgumentNullException>(() =>
			new SqlServerAuditStore(
				null!,
				AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>()));
	}

	[Fact]
	public void Throw_for_null_logger()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit"
		});

		Should.Throw<ArgumentNullException>(() =>
			new SqlServerAuditStore(options, AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), null!));
	}

	[Fact]
	public void Throw_for_empty_connection_string()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = string.Empty
		});

		Should.Throw<ArgumentException>(() =>
			new SqlServerAuditStore(
				options,
				AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>()));
	}

	[Fact]
	public void Throw_for_null_connection_string()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = null!
		});

		Should.Throw<ArgumentException>(() =>
			new SqlServerAuditStore(
				options,
				AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>()));
	}

	[Theory]
	[InlineData("invalid-schema")]
	[InlineData("schema.name")]
	[InlineData("schema name")]
	[InlineData("schema;drop")]
	[InlineData("schema'name")]
	public void Throw_for_invalid_schema_name(string schemaName)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit",
			SchemaName = schemaName
		});

		Should.Throw<ArgumentException>(() =>
			new SqlServerAuditStore(
				options,
				AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>()));
	}

	[Theory]
	[InlineData("invalid-table")]
	[InlineData("table.name")]
	[InlineData("table name")]
	[InlineData("table;drop")]
	[InlineData("table'name")]
	public void Throw_for_invalid_table_name(string tableName)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit",
			TableName = tableName
		});

		Should.Throw<ArgumentException>(() =>
			new SqlServerAuditStore(
				options,
				AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>()));
	}

	[Theory]
	[InlineData("audit")]
	[InlineData("AUDIT")]
	[InlineData("audit_events")]
	[InlineData("my_schema_123")]
	[InlineData("dbo")]
	public void Accept_valid_schema_names(string schemaName)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit",
			SchemaName = schemaName
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		store.ShouldNotBeNull();
		store.Dispose();
	}

	[Theory]
	[InlineData("AuditEvents")]
	[InlineData("AUDIT_EVENTS")]
	[InlineData("events123")]
	[InlineData("T")]
	public void Accept_valid_table_names(string tableName)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit",
			TableName = tableName
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		store.ShouldNotBeNull();
		store.Dispose();
	}

	[Fact]
	public void Be_disposable()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit"
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		// Should not throw
		store.Dispose();
	}

	[Fact]
	public void Handle_double_dispose_safely()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit"
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		// Double dispose should not throw
		store.Dispose();
		store.Dispose();
	}

	[Fact]
	public void Implement_IAuditStore()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit"
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		store.ShouldBeAssignableTo<Excalibur.Compliance.IAuditStore>();
		store.Dispose();
	}

	[Fact]
	public void Implement_IDisposable()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=localhost;Database=Audit"
		});

		var store = new SqlServerAuditStore(
			options,
			AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());

		store.ShouldBeAssignableTo<IDisposable>();
		store.Dispose();
	}

	[Fact]
	public async Task Throw_for_null_audit_event_in_store_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<ArgumentNullException>(() =>
			store.StoreAsync(null!, CancellationToken.None));
	}

	[Fact]
	public async Task Throw_for_empty_event_id_in_get_by_id_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<ArgumentException>(() =>
			store.GetByIdAsync(string.Empty, CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_get_by_id_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.GetByIdAsync("evt-1", CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_query_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.QueryAsync(new Excalibur.Compliance.AuditQuery(), CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_count_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.CountAsync(new Excalibur.Compliance.AuditQuery(), CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_verify_chain_integrity_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.VerifyChainIntegrityAsync(
				DateTimeOffset.UtcNow.AddHours(-1),
				DateTimeOffset.UtcNow,
				CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_get_last_event_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.GetLastEventAsync(CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_sql_unavailable_for_purge_expired_async()
	{
		// Rebound from EnforceRetentionAsync, which no longer exists on the store: deletion moved to the
		// purge capability, and retention is now expressed as an estate-wide member plus a tenant-scoped one.
		// The property this arm holds is unchanged — an unreachable database must surface as a failure rather
		// than a quiet no-op, because a retention pass that cannot reach its data must not look like one that
		// found nothing to delete.
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<Exception>(() =>
			store.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(-30), CancellationToken.None));
	}

	[Fact]
	public async Task Throw_for_null_batch_in_store_batch_async()
	{
		using var store = CreateUnavailableStore();

		await Should.ThrowAsync<ArgumentNullException>(() =>
			store.StoreBatchAsync(null!, CancellationToken.None));
	}

	[Fact]
	public async Task Return_empty_result_for_empty_batch()
	{
		using var store = CreateUnavailableStore();

		var result = await store.StoreBatchAsync(Array.Empty<Excalibur.Compliance.AuditEvent>(), CancellationToken.None);

		result.ShouldBeEmpty();
	}

	[Fact]
	public async Task Honor_cancellation_before_store_batch_processing()
	{
		using var store = CreateUnavailableStore();
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();
		var events = new[]
		{
			CreateAuditEvent("evt-cancel")
		};

		await Should.ThrowAsync<OperationCanceledException>(() =>
			store.StoreBatchAsync(events, cts.Token));
	}

	[Fact]
	public void Canonicalization_is_deterministic()
	{
		// qa71t5: the per-store ComputeEventHash was removed; integrity hashing moved to the shared keyed-MAC
		// strategy over AuditEventCanonicalizer. Determinism now lives in the canonicalizer (the same event →
		// byte-identical canonical content), which is what makes write-tag == verify-tag.
		var evt = CreateAuditEvent("evt-hash");

		var c1 = Excalibur.AuditLogging.AuditEventCanonicalizer.Canonicalize(evt);
		var c2 = Excalibur.AuditLogging.AuditEventCanonicalizer.Canonicalize(evt);

		c1.Length.ShouldBeGreaterThan(0);
		c1.ShouldBe(c2);
	}

	[Fact]
	public void Build_query_clauses_include_all_filters()
	{
		// BuildQueryClauses became an INSTANCE method when the store gained an ambient ITenantContext:
		// the tenant term is now resolved from the instance rather than passed in. Binding it as Static
		// returned null and Invoke(null, ...) threw NullReferenceException at RUNTIME — invisible to the
		// compiler, because the member is bound by string.
		var store = new SqlServerAuditStore(
			Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
			{
				ConnectionString = "Server=localhost;Database=Audit"
			}),
			AnnotationOptions(),
			AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(),
			tenantContext: new TestTenantContext(),
			EnabledTestLogger.Create<SqlServerAuditStore>());

		var method = typeof(SqlServerAuditStore).GetMethod(
			"BuildQueryClauses",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
			binder: null,
			types: [typeof(Excalibur.Compliance.AuditQuery), typeof(IReadOnlyList<(string KeyId, byte[] Hash)>)],
			modifiers: null);

		method.ShouldNotBeNull(
			"SqlServerAuditStore.BuildQueryClauses(AuditQuery, IReadOnlyList<(string, byte[])>) was not found. The private signature "
			+ "changed; this reflection-bound test must be updated in lockstep.");
		var query = new Excalibur.Compliance.AuditQuery
		{
			StartDate = DateTimeOffset.UtcNow.AddDays(-1),
			EndDate = DateTimeOffset.UtcNow,
			EventTypes = [Excalibur.Compliance.AuditEventType.DataAccess],
			Outcomes = [Excalibur.Compliance.AuditOutcome.Success],
			ActorId = "actor-1",
			ResourceId = "resource-1",
			ResourceType = "document",
			MinimumClassification = Excalibur.Compliance.DataClassification.Confidential,
			CorrelationId = "corr-1",
			Action = "read",
			IpAddress = "127.0.0.1"
		};

		var tuple = method.Invoke(store, [query, new List<(string KeyId, byte[] Hash)> { ("k1", new byte[32]), ("k2", new byte[32]) }])!;
		var whereClauses = (List<string>)(tuple.GetType().GetProperty("WhereClauses")?.GetValue(tuple)
			?? tuple.GetType().GetField("Item1")?.GetValue(tuple)!)!;

		whereClauses.ShouldContain("[Timestamp] >= @StartDate");
		whereClauses.ShouldContain("[Timestamp] <= @EndDate");
		whereClauses.ShouldContain("EventType IN @EventTypes");
		whereClauses.ShouldContain("Outcome IN @Outcomes");
		// The actor filter goes through the actor index; a row with no index (written before it existed) is
		// matched by its plaintext actor id.
		whereClauses.ShouldContain("((ActorIdHashKeyId = @ActorIdHashKeyId0 AND ActorIdHash = @ActorIdHash0) OR (ActorIdHashKeyId = @ActorIdHashKeyId1 AND ActorIdHash = @ActorIdHash1) OR (ActorIdHashKeyId IS NULL AND ActorIdHash IS NULL AND ActorId = @ActorId))");
		whereClauses.ShouldContain("ResourceId = @ResourceId");
		whereClauses.ShouldContain("ResourceType = @ResourceType");
		whereClauses.ShouldContain("ResourceClassification >= @MinClassification");
		// NULL-safe form. A bare "TenantId = @TenantId" never matches a row whose tenant column is
		// NULL, which is how every untenanted row became unreadable through QueryAsync. Asserting the
		// bare form here would re-encode that defect; COALESCE is the corrected shape.
		// Asserted as a SUBSTRING of some clause, not as an exact element. The store emits the NULL-safe
		// comparison hardened with DATALENGTH and a VARBINARY CONVERT, so that a case- or
		// accent-insensitive column collation cannot match one tenant's rows under another tenant's id.
		// An exact-element assertion binds the unhardened form and goes RED when the clause is
		// strengthened, which is the wrong direction for a guard to fail in.
		whereClauses.ShouldContain(
			clause => clause.Contains("COALESCE(TenantId, @UntenantedSentinel) = @TenantId", StringComparison.Ordinal),
			"the tenant predicate must use the NULL-safe COALESCE form; a bare TenantId = @TenantId never "
			+ "matches an untenanted row, because in SQL NULL = anything is never true");
		whereClauses.ShouldContain("CorrelationId = @CorrelationId");
		whereClauses.ShouldContain("[Action] = @Action");
		whereClauses.ShouldContain("IpAddress = @IpAddress");
	}

	[Fact]
	public void Map_to_audit_event_maps_metadata_and_core_fields()
	{
		var rowType = typeof(SqlServerAuditStore).GetNestedType(
			"AuditEventRow",
			System.Reflection.BindingFlags.NonPublic)!;
		var row = Activator.CreateInstance(rowType)!;

		SetInitProperty(rowType, row, "EventId", "evt-map");
		SetInitProperty(rowType, row, "EventType", (int)Excalibur.Compliance.AuditEventType.DataAccess);
		SetInitProperty(rowType, row, "Action", "read");
		SetInitProperty(rowType, row, "Outcome", (int)Excalibur.Compliance.AuditOutcome.Success);
		SetInitProperty(rowType, row, "Timestamp", DateTimeOffset.UtcNow);
		SetInitProperty(rowType, row, "ActorId", "actor-1");
		SetInitProperty(rowType, row, "Metadata", "{\"k\":\"v\"}");
		SetInitProperty(rowType, row, "EventHash", "hash");

		var mapMethod = typeof(SqlServerAuditStore).GetMethod(
			"MapToAuditEvent",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
			binder: null,
			types: [rowType],
			modifiers: null);

		mapMethod.ShouldNotBeNull(
			$"SqlServerAuditStore.MapToAuditEvent({rowType.Name}) was not found. The private signature "
			+ "changed; this reflection-bound test must be updated in lockstep.");
		var mapped = (Excalibur.Compliance.AuditEvent)mapMethod.Invoke(null, [row])!;

		mapped.EventId.ShouldBe("evt-map");
		mapped.Action.ShouldBe("read");
		mapped.Metadata.ShouldNotBeNull();
		mapped.Metadata!["k"].ShouldBe("v");
	}

	private static void SetInitProperty(Type rowType, object row, string propertyName, object? value)
	{
		var property = rowType.GetProperty(propertyName)!;
		property.SetValue(row, value);
	}

	private static SqlServerAuditStore CreateUnavailableStore()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
		{
			ConnectionString = "Server=tcp:127.0.0.1,1;Database=AuditDb;User Id=sa;Password=Password123!;TrustServerCertificate=True;Connect Timeout=1;",
			CommandTimeoutSeconds = 1
		});

		return new SqlServerAuditStore(options, AnnotationOptions(), AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(), tenantContext: new TestTenantContext(), EnabledTestLogger.Create<SqlServerAuditStore>());
	}

	private static Excalibur.Compliance.AuditEvent CreateAuditEvent(string eventId) => new()
	{
		EventId = eventId,
		EventType = Excalibur.Compliance.AuditEventType.DataAccess,
		Action = "read",
		Outcome = Excalibur.Compliance.AuditOutcome.Success,
		Timestamp = DateTimeOffset.UtcNow,
		ActorId = "actor-1",
		ResourceClassification = Excalibur.Compliance.DataClassification.Confidential,
		EventHash = "hash"
	};

	/// <summary>
	/// The annotation-store options the audit store now requires so retention can cascade into annotations.
	/// A valid instance is supplied at every site so the argument-null arms keep testing the parameter they
	/// name — inserting a null here would silently change which parameter each of those arms is about.
	/// </summary>
	private static Microsoft.Extensions.Options.IOptions<SqlServerAuditAnnotationStoreOptions> AnnotationOptions() =>
		Microsoft.Extensions.Options.Options.Create(new SqlServerAuditAnnotationStoreOptions
		{
			ConnectionString = "Server=(local);Database=Test;Integrated Security=true;",
			SchemaName = "audit",
			TableName = "AuditAnnotations",
		});
}