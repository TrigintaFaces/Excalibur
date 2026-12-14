// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

using Excalibur.Cdc.SqlServer;
using Excalibur.Data;
using Excalibur.Data.DataProcessing;
using Excalibur.Data.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.BackfillVerification;

/// <summary>One provider exercise shared by xUnit and a published native executable; no substitute SQL/CDC implementation.</summary>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "This shared acceptance exercise deliberately composes real SQL CDC, durable tasks, scoped processors and consumer writes in one managed/native proof.")]
internal static partial class SqlServerCdcBackfillCutoverExercise
{
    internal static string FindSchemaDirectory()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "Scripts");
        if (File.Exists(Path.Combine(copied, "003_CreateCdcBackfillCutoverSchema.sql")))
        {
            return copied;
        }
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Excalibur", "Excalibur.Cdc.SqlServer", "Scripts");
            if (File.Exists(Path.Combine(candidate, "003_CreateCdcBackfillCutoverSchema.sql")))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("The shipping CDC schema scripts must be available to this exercise.");
    }

    internal static async Task<int> RunAsync(string masterConnectionString, string schemaDirectory, CancellationToken cancellationToken)
    {
        var database = "CutoverProbe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var master = new Store(masterConnectionString);
        await master.ExecuteAsync($"CREATE DATABASE [{database}];", cancellationToken).ConfigureAwait(false);
        try
        {
            var store = new Store(new SqlConnectionStringBuilder(masterConnectionString) { InitialCatalog = database }.ConnectionString);
            await SetupAsync(store, schemaDirectory, cancellationToken).ConfigureAwait(false);
            return await VerifyAsync(store, database, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The generated identifier belongs only to this exercise; never use a caller-provided database name here.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];", cleanup.Token)
                .ConfigureAwait(false);
        }
    }

    private static async Task SetupAsync(Store store, string schemaDirectory, CancellationToken cancellationToken)
    {
        var offset = Convert.ToInt32(await store.ScalarAsync("SELECT DATEPART(TZOFFSET, SYSDATETIMEOFFSET());", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        Require(offset == 0, "This deterministic fixture must use SQL Server UTC; do not infer the production source timezone.");
        await store.ExecuteAsync("EXEC sys.sp_cdc_enable_db;", cancellationToken).ConfigureAwait(false);
        foreach (var script in new[] { "001_CreateCdcStateSchema.sql", "003_CreateCdcBackfillCutoverSchema.sql", "001_CreateDataProcessingSchema.sql" })
        {
            await ApplyScriptAsync(store, schemaDirectory, script, cancellationToken).ConfigureAwait(false);
        }
        // Recreate the previous schema shape in the isolated database, retaining a real ordinary task.
        await store.ExecuteAsync("""
            ALTER TABLE DataProcessor.DataTaskRequests DROP CONSTRAINT CK_DataTaskRequests_BackfillWindow;
            ALTER TABLE DataProcessor.DataTaskRequests DROP COLUMN BackfillOperationId,BackfillCutoffUtc,BackfillFromUtc;
            INSERT DataProcessor.DataTaskRequests(DataTaskId,CreatedAt,RecordType,Attempts,MaxAttempts,CompletedCount,ProcessedCursor)
                VALUES(NEWID(),SYSDATETIMEOFFSET(),N'migration-only',1,3,7,N'legacy-cursor');
            """, cancellationToken).ConfigureAwait(false);
        await ApplyScriptAsync(store, schemaDirectory, "002_AddBackfillWindow.sql", cancellationToken).ConfigureAwait(false);
        await ApplyScriptAsync(store, schemaDirectory, "002_AddBackfillWindow.sql", cancellationToken).ConfigureAwait(false);
        Require(await store.CountAsync("""
            SELECT COUNT(*) FROM DataProcessor.DataTaskRequests WHERE RecordType=N'migration-only'
                AND Attempts=1 AND MaxAttempts=3 AND CompletedCount=7 AND ProcessedCursor=N'legacy-cursor'
                AND BackfillOperationId IS NULL AND BackfillCutoffUtc IS NULL AND BackfillFromUtc IS NULL;
            """, cancellationToken).ConfigureAwait(false) == 1, "The shipping migration changed an existing ordinary task or failed repeat application.");
        await store.ExecuteAsync("""
            DELETE DataProcessor.DataTaskRequests WHERE RecordType=N'migration-only';
            CREATE TABLE dbo.Customers(Id int NOT NULL PRIMARY KEY, Value nvarchar(80) NOT NULL, ChangedAtUtc datetime2(7) NOT NULL);
            CREATE TABLE dbo.TargetCustomers(Id int NOT NULL PRIMARY KEY, Value nvarchar(80) NOT NULL DEFAULT N'', IsDeleted bit NOT NULL, Writes int NOT NULL DEFAULT 1);
            """, cancellationToken).ConfigureAwait(false);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                await store.ExecuteAsync("EXEC sys.sp_cdc_enable_table @source_schema=N'dbo', @source_name=N'Customers', @role_name=NULL, @supports_net_changes=0;", cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            catch (SqlException exception) when (DateTimeOffset.UtcNow < deadline &&
                (exception.Message.Contains("SQLServerAgent is starting", StringComparison.OrdinalIgnoreCase) || exception.Message.Contains("14258", StringComparison.Ordinal)))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false); // delay-ok: Retry SQL Agent startup (14258); the 60s retry deadline refuses continued failure.
            }
        }
    }

    private static async Task ApplyScriptAsync(Store store, string schemaDirectory, string script, CancellationToken cancellationToken)
    {
        var path = Path.Combine(schemaDirectory, script);
        if (!File.Exists(path))
        {
            path = Path.GetFullPath(Path.Combine(schemaDirectory, "..", "..", "Excalibur.Data.DataProcessing", "Scripts", script));
        }
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var batch = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Length > 0)
                {
                    await store.ExecuteAsync(batch.ToString(), cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                }
            }
            else
            {
                batch.AppendLine(line);
            }
        }
        if (batch.Length > 0)
        {
            await store.ExecuteAsync(batch.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "The acceptance sequence binds one durable operation across actual coordinator, CDC, task manager and target effects; splitting its state would obscure the race and restart assertions.")]
    private static async Task<int> VerifyAsync(Store store, string database, CancellationToken cancellationToken)
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            Require(condition, message);
            checks++;
        }
        var oldDate = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fromDate = oldDate.AddYears(-1);
        await store.ExecuteAsync("""
            INSERT dbo.Customers VALUES (1,N'history-1',@old),(2,N'history-2',@old),(3,N'history-3',@middle),(4,N'before-from',@excluded);
            """, cancellationToken, ("@old", oldDate), ("@middle", fromDate.AddMonths(6)), ("@excluded", fromDate.AddDays(-1))).ConfigureAwait(false);
        await store.WaitForCapturedAsync(4, cancellationToken).ConfigureAwait(false);
        await store.ExecuteAsync("WAITFOR DELAY '00:00:00.020'; INSERT dbo.Customers VALUES(10,N'exact-boundary',@old);", cancellationToken, ("@old", fromDate)).ConfigureAwait(false);
        await store.WaitForCapturedAsync(5, cancellationToken).ConfigureAwait(false);
        var sqlCutoff = (DateTime)(await store.ScalarAsync("""
            SELECT sys.fn_cdc_map_lsn_to_time(__$start_lsn) FROM cdc.dbo_Customers_CT WHERE Id=10 AND __$operation=2;
            """, cancellationToken).ConfigureAwait(false))!;
        var cutoff = new DateTimeOffset(DateTime.SpecifyKind(sqlCutoff, DateTimeKind.Utc));
        var window = new BackfillWindow(Guid.NewGuid(), cutoff, new DateTimeOffset(fromDate));
        var options = NewOptions(database);
        SqlServerCdcCutoverCoordinator Coordinator() => new(() => new SqlConnection(store.ConnectionString), () => new SqlConnection(store.ConnectionString));

        // Both calls pass independently through the real durable initialization transaction.
        var initializers = await Task.WhenAll(
            Coordinator().GetOrCreateAsync(window, options, TimeZoneInfo.Utc, cancellationToken),
            Coordinator().GetOrCreateAsync(window, options, TimeZoneInfo.Utc, cancellationToken)).ConfigureAwait(false);
        var cutover = initializers[0];
        Check(cutover.InitialPosition.AsSpan().SequenceEqual(initializers[1].InitialPosition), "Concurrent initialization published different LSNs.");
        Check(await store.CountAsync("SELECT COUNT(*) FROM dbo.CdcBackfillCutovers WHERE OperationId=@id;", cancellationToken, ("@id", window.OperationId)).ConfigureAwait(false) == 1,
            "Concurrent initialization must store one durable operation.");
        Check(await store.CountAsync("SELECT COUNT(*) FROM Cdc.CdcProcessingState;", cancellationToken).ConfigureAwait(false) == 0,
            "An initialized cutover is not a completed delivery checkpoint.");
        var copy = cutover.InitialPosition;
        copy[0] ^= 0xff;
        Check(!copy.AsSpan().SequenceEqual(cutover.InitialPosition), "The published cutover exposed mutable position storage.");
        await MustRefuseAsync(() => Coordinator().GetOrCreateAsync(new BackfillWindow(window.OperationId, cutoff.AddMinutes(1), window.FromUtc), options, TimeZoneInfo.Utc, cancellationToken))
            .ConfigureAwait(false);
        checks++;
        var changedSource = NewOptions(database);
        changedSource.DatabaseConnectionIdentifier = "another-source";
        await MustRefuseAsync(() => Coordinator().GetOrCreateAsync(window, changedSource, TimeZoneInfo.Utc, cancellationToken)).ConfigureAwait(false);
        checks++;
        var changedZone = TimeZoneInfo.CreateCustomTimeZone("different-UTC-identity", TimeSpan.Zero, "different UTC", "different UTC");
        await MustRefuseAsync(() => Coordinator().GetOrCreateAsync(window, options, changedZone, cancellationToken)).ConfigureAwait(false);
        checks++;
        var future = new BackfillWindow(Guid.NewGuid(), cutoff.AddYears(1));
        await MustRefuseAsync(() => Coordinator().GetOrCreateAsync(future, options, TimeZoneInfo.Utc, cancellationToken)).ConfigureAwait(false);
        Check(await store.CountAsync("SELECT COUNT(*) FROM dbo.CdcBackfillCutovers WHERE OperationId=@id;", cancellationToken, ("@id", future.OperationId)).ConfigureAwait(false) == 0,
            "An unbracketed cutoff left durable initialization behind.");

        // Both rows commit after cutover; one deliberately carries a much older business date.
        await store.ExecuteAsync("INSERT dbo.Customers VALUES(11,N'old-business-new-commit',@old),(30,N'business-at-cutoff',@cutoff);", cancellationToken,
            ("@old", fromDate), ("@cutoff", cutoff.UtcDateTime)).ConfigureAwait(false);
        await store.WaitForCapturedAsync(7, cancellationToken).ConfigureAwait(false);
        var restored = await Coordinator().GetOrCreateAsync(window, options, TimeZoneInfo.Utc, cancellationToken).ConfigureAwait(false);
        Check(restored.InitialPosition.AsSpan().SequenceEqual(cutover.InitialPosition), "Restart recomputed the initial position from a newer high-water mark.");
        Check(restored.Window == window, "Restart lost or changed the shared historical window.");
        options.UseCutover(restored);

        await using var source = new SqlConnection(store.ConnectionString);
        using var lifetime = new Lifetime();
        await using var cdc = NewCdcProcessor(store, options, source, lifetime);
        var delivered = new List<int>();
        async Task Apply(DataChangeEvent change, CancellationToken token)
        {
            var idChange = change.Changes.Single(static item => item.ColumnName == "Id");
            var id = Convert.ToInt32(idChange.NewValue ?? idChange.OldValue, CultureInfo.InvariantCulture);
            var valueChange = change.Changes.Single(static item => item.ColumnName == "Value");
            var value = Convert.ToString(valueChange.NewValue ?? valueChange.OldValue, CultureInfo.InvariantCulture)!;
            await store.ApplyCdcAsync(id, value, change.ChangeType == DataChangeType.Delete, token).ConfigureAwait(false);
            delivered.Add(id);
        }
        await cdc.ProcessBatchAsync(Apply, cancellationToken).ConfigureAwait(false);
        Check(delivered.Order().SequenceEqual(new[] { 10, 11, 30 }), "CDC did not include the cutoff commit and the later commit carrying an old business date.");
        Check(await store.CountAsync("SELECT COUNT(*) FROM Cdc.CdcProcessingState WHERE DatabaseConnectionIdentifier=@id;", cancellationToken,
            ("@id", cutover.CheckpointIdentifier)).ConfigureAwait(false) == 1, "CDC checkpoint was not isolated by operation identity.");

        var target = await SqlServerBackfillStore<Row>.CreateAsync(() => new SqlConnection(store.ConnectionString),
            new SqlServerBackfillOptions<Row>("dbo", "TargetCustomers", "IsDeleted",
                [new("Id", SqlDbType.Int, static row => row.Id)],
                [new("Value", SqlDbType.NVarChar, static row => row.Value, size: 80)]), cancellationToken).ConfigureAwait(false);
        var raceProbe = new Probe(store, window, target) { FailAfterInsertId = 3 };
        var raced = new HashSet<int>();
        var capturedCount = 7;
        raceProbe.AfterExists = async (rows, covered, token) =>
        {
            foreach (var (row, index) in rows.Select(static (row, index) => (row, index)))
            {
                if (covered[index] || row.Id is not (1 or 2) || !raced.Add(row.Id))
                {
                    continue;
                }
                // The caller still receives the stale false result after the real CDC write commits.
                await store.ExecuteAsync(row.Id == 1 ? "UPDATE dbo.Customers SET Value=N'newer-cdc' WHERE Id=1;" : "DELETE dbo.Customers WHERE Id=2;", token).ConfigureAwait(false);
                capturedCount += row.Id == 1 ? 2 : 1;
                await store.WaitForCapturedAsync(capturedCount, token).ConfigureAwait(false);
                await cdc.ProcessBatchAsync(Apply, token).ConfigureAwait(false);
            }
        };
        Guid taskId;
        await using (var provider = BuildProvider(raceProbe, producerBatchSize: 3))
        await using (var scope = provider.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IDataOrchestrationManager>();
            await using var competingScope = provider.CreateAsyncScope();
            var competingManager = competingScope.ServiceProvider.GetRequiredService<IDataOrchestrationManager>();
            var enqueued = await Task.WhenAll(
                manager.AddDataTaskForRecordTypeAsync("CdcBackfillProbe", window, cancellationToken),
                competingManager.AddDataTaskForRecordTypeAsync("CdcBackfillProbe", window, cancellationToken)).ConfigureAwait(false);
            taskId = enqueued[0];
            Check(enqueued[1] == taskId, "Concurrent enqueue created two task identities for the same operation.");
            Check(await store.CountAsync("SELECT COUNT(*) FROM DataProcessor.DataTaskRequests WHERE BackfillOperationId=@operation;", cancellationToken,
                ("@operation", window.OperationId)).ConfigureAwait(false) == 1, "Concurrent enqueue stored duplicate backfill tasks.");
            await MustRefuseChangedEnqueueAsync(() => competingManager.AddDataTaskForRecordTypeAsync("CdcBackfillProbe",
                new BackfillWindow(window.OperationId, cutoff.AddMinutes(1), window.FromUtc), cancellationToken)).ConfigureAwait(false);
            checks++;
            await MustFailAfterWriteAsync(() => manager.ProcessDataTasksAsync(cancellationToken)).ConfigureAwait(false);
        }
        Check(raced.SetEquals(new[] { 1, 2 }), "Both stale existence races must actually execute.");
        Check(raceProbe.AlreadyCoveredWrites == 2, "Stale existence results bypassed the atomic insert-if-missing decision.");
        Check(await store.TargetMatchesAsync(1, "newer-cdc", false, 1, cancellationToken).ConfigureAwait(false), "Backfill overwrote a newer CDC update.");
        Check(await store.TargetMatchesAsync(2, "history-2", true, 1, cancellationToken).ConfigureAwait(false), "Backfill resurrected a CDC tombstone.");
        Check(await store.TargetMatchesAsync(3, "history-3", false, 1, cancellationToken).ConfigureAwait(false), "The interrupted write did not commit before the injected failure.");
        Check(await store.CountAsync("""
            SELECT COUNT(*) FROM DataProcessor.DataTaskRequests WHERE DataTaskId=@id AND BackfillOperationId=@operation
                AND BackfillCutoffUtc=@cutoff AND BackfillFromUtc=@from AND ProcessedCursor IS NULL;
            """, cancellationToken, ("@id", taskId), ("@operation", window.OperationId), ("@cutoff", cutoff), ("@from", window.FromUtc)).ConfigureAwait(false) == 1,
            "The failed run lost its window or checkpointed past the interrupted page.");

        var retryProbe = new Probe(store, window, target);
        await using (var provider = BuildProvider(retryProbe, producerBatchSize: 1))
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDataOrchestrationManager>().ProcessDataTasksAsync(cancellationToken).ConfigureAwait(false);
        }
        Check(retryProbe.FetchedIds.SequenceEqual(new[] { 1, 3, 11, 10 }), "Newest-first composite pagination skipped equal-date rows, reversed different dates, included excluded bounds, or failed durable restart.");
        Check(retryProbe.BatchCalls > 0 && retryProbe.InsertCalls == 0, "All-covered retry pages should advance without attempting target inserts.");
        Check(await store.CountAsync("SELECT COUNT(*) FROM DataProcessor.DataTaskRequests WHERE DataTaskId=@id;", cancellationToken, ("@id", taskId)).ConfigureAwait(false) == 0,
            "A fully covered retry did not finish its durable task.");
        Check(await store.TargetMatchesAsync(3, "history-3", false, 1, cancellationToken).ConfigureAwait(false), "Replay duplicated the target effect committed before failure.");
        Check(await store.CountAsync("SELECT COUNT(*) FROM dbo.TargetCustomers WHERE Id=4;", cancellationToken).ConfigureAwait(false) == 0, "Backfill ignored the lower historical bound.");

        await using (var restartedSource = new SqlConnection(store.ConnectionString))
        await using (var restarted = NewCdcProcessor(store, options, restartedSource, lifetime))
        {
            var repeated = 0;
            await restarted.ProcessBatchAsync((_, _) => { repeated++; return Task.CompletedTask; }, cancellationToken).ConfigureAwait(false);
            Check(repeated == 0, "Saved delivery checkpoint did not take precedence over initialization after restart.");
        }
        var otherWindow = new BackfillWindow(Guid.NewGuid(), cutoff, window.FromUtc);
        var otherCutover = await Coordinator().GetOrCreateAsync(otherWindow, options, TimeZoneInfo.Utc, cancellationToken).ConfigureAwait(false);
        Check(otherCutover.CheckpointIdentifier != cutover.CheckpointIdentifier, "Different operations shared a delivery checkpoint identity.");
        var otherOptions = NewOptions(database);
        otherOptions.UseCutover(otherCutover);
        await using (var independentSource = new SqlConnection(store.ConnectionString))
        await using (var independent = NewCdcProcessor(store, otherOptions, independentSource, lifetime))
        {
            var independentIds = new List<int>();
            await independent.ProcessBatchAsync((change, _) =>
            {
                var id = change.Changes.Single(static item => item.ColumnName == "Id");
                independentIds.Add(Convert.ToInt32(id.NewValue ?? id.OldValue, CultureInfo.InvariantCulture));
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
            Check(independentIds.Contains(10) && independentIds.Contains(11), "A new operation adopted a previous operation's completed checkpoint.");
        }

        // Global mapping history exists, but this capture was enabled after a gap between mapping entries.
        await store.ExecuteAsync("""
            WAITFOR DELAY '00:00:00.020';
            CREATE TABLE dbo.LateCustomers(Id int NOT NULL PRIMARY KEY);
            EXEC sys.sp_cdc_enable_table @source_schema=N'dbo', @source_name=N'LateCustomers', @role_name=NULL, @supports_net_changes=0;
            INSERT dbo.Customers VALUES(31,N'after-late-capture',@old);
            INSERT dbo.LateCustomers VALUES(1);
            """, cancellationToken, ("@old", oldDate)).ConfigureAwait(false);
        await store.WaitForCapturedAsync(11, cancellationToken).ConfigureAwait(false);
        var lowerTime = (DateTime)(await store.ScalarAsync("""
            SELECT MAX(tran_end_time) FROM cdc.lsn_time_mapping WHERE start_lsn < sys.fn_cdc_get_min_lsn(N'dbo_LateCustomers');
            """, cancellationToken).ConfigureAwait(false))!;
        var lateCutoff = new DateTimeOffset(DateTime.SpecifyKind(lowerTime.AddMilliseconds(3), DateTimeKind.Utc));
        Check(await store.CountAsync("""
            SELECT CASE WHEN sys.fn_cdc_get_min_lsn(N'dbo_LateCustomers')<>0x00000000000000000000
                AND sys.fn_cdc_map_time_to_lsn(N'smallest greater than or equal',@cutoff)>=sys.fn_cdc_get_min_lsn(N'dbo_LateCustomers')
                AND sys.fn_cdc_map_time_to_lsn(N'largest less than or equal',@cutoff)<sys.fn_cdc_get_min_lsn(N'dbo_LateCustomers')
                THEN 1 ELSE 0 END;
            """, cancellationToken, ("@cutoff", lateCutoff.UtcDateTime)).ConfigureAwait(false) == 1,
            "The late-capture control must have a valid upper bracket and an invalid lower bracket; otherwise it cannot detect removal of the lower-bound guard.");
        var lateOptions = NewOptions(database);
        lateOptions.Tables.Add(new CdcTableConfig { TableName = "dbo.LateCustomers", CaptureInstance = "dbo_LateCustomers" });
        var lateWindow = new BackfillWindow(Guid.NewGuid(), lateCutoff, window.FromUtc);
        await MustRefuseAsync(() => Coordinator().GetOrCreateAsync(lateWindow, lateOptions, TimeZoneInfo.Utc, cancellationToken)).ConfigureAwait(false);
        Check(await store.CountAsync("SELECT COUNT(*) FROM dbo.CdcBackfillCutovers WHERE OperationId=@id;", cancellationToken,
            ("@id", lateWindow.OperationId)).ConfigureAwait(false) == 0, "A late-enabled capture was mistaken for retained history through the cutoff.");
        return checks + await VerifyCostAsync(store, window, cancellationToken).ConfigureAwait(false);
    }

    private static DatabaseOptions NewOptions(string database) => new(database, "cutover-source", "cutover-state")
    {
        Tables = [new CdcTableConfig { TableName = "dbo.Customers", CaptureInstance = "dbo_Customers" }],
        QueueSize = 16,
        ProducerBatchSize = 16,
        ConsumerBatchSize = 4,
    };

    private static CdcProcessor NewCdcProcessor(Store store, DatabaseOptions options, SqlConnection source, Lifetime lifetime) =>
        new(lifetime, options, new CdcRepository(source), () => new SqlConnection(store.ConnectionString),
            Options.Create(new SqlServerCdcStateStoreOptions()), new SqlDataAccessPolicyFactory(NullLogger<SqlDataAccessPolicyFactory>.Instance),
            TimeProvider.System, NullLogger<CdcProcessor>.Instance);

    private static ServiceProvider BuildProvider(Probe probe, int producerBatchSize)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddSingleton(probe);
        services.AddDataProcessing(builder => builder.ConnectionFactory(() => new SqlConnection(probe.Store.ConnectionString)).AddProcessor<BackfillProcessor>());
        services.AddBackfillRecordHandler<BackfillHandler, Row>();
        services.AddSingleton<IOptions<DataProcessingOptions>>(Options.Create(new DataProcessingOptions
        {
            SchemaName = "DataProcessor",
            TableName = "DataTaskRequests",
            ProducerBatchSize = producerBatchSize,
            ConsumerBatchSize = 3,
            QueueSize = 3,
            MaxAttempts = 3,
        }));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task MustRefuseAsync<T>(Func<Task<T>> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("Incompatible or unreadable cutover initialization succeeded.");
    }

    private static async Task MustRefuseChangedEnqueueAsync(Func<Task<Guid>> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationFailedException exception) when (exception.InnerException is SqlException { Number: 51002 })
        {
            return;
        }
        throw new InvalidOperationException("Changed backfill enqueue bounds did not raise the provider's 51002 refusal.");
    }

    private static async Task MustFailAfterWriteAsync(Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (AggregateException exception) when (exception.Flatten().InnerExceptions.Any(static failure => failure.Message == "interrupted-after-target-commit"))
        {
            return;
        }
        throw new InvalidOperationException("The interrupted target commit must fail the durable task before checkpointing it.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal sealed record Row(int Id, string Value, DateTime ChangedAtUtc);

    internal sealed class Probe(Store store, BackfillWindow window, SqlServerBackfillStore<Row> target)
    {
        internal Store Store { get; } = store;
        internal BackfillWindow Window { get; } = window;
        internal SqlServerBackfillStore<Row> Target { get; } = target;
        internal List<int> FetchedIds { get; } = [];
        internal int? FailAfterInsertId { get; init; }
        internal int BatchCalls { get; set; }
        internal int InsertCalls { get; set; }
        internal int AlreadyCoveredWrites { get; set; }
        internal Func<IReadOnlyList<Row>, IReadOnlyList<bool>, CancellationToken, Task>? AfterExists { get; set; }
    }

    [DataTaskRecordType("CdcBackfillProbe")]
    internal sealed class BackfillProcessor(IHostApplicationLifetime lifetime, IOptions<DataProcessingOptions> options,
        IServiceProvider services, ILogger<BackfillProcessor> logger, Probe probe)
        : DataProcessor<Row>(lifetime, options, services, logger), IBackfillRecordFetcher<Row>
    {
        public override Task<CursorFetchResult<Row>> FetchBatchAsync(string? cursor, int batchSize, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Backfill must use the window-aware source path.");

        public async Task<CursorFetchResult<Row>> FetchBatchAsync(BackfillWindow window, string? cursor, int batchSize, CancellationToken cancellationToken)
        {
            Require(window == probe.Window, "A restarted task changed or omitted its persisted window.");
            var cursorDate = DateTime.MaxValue;
            var cursorId = int.MaxValue;
            if (cursor is not null)
            {
                var parts = cursor.Split('|');
                cursorDate = new DateTime(long.Parse(parts[0], CultureInfo.InvariantCulture), DateTimeKind.Utc);
                cursorId = int.Parse(parts[1], CultureInfo.InvariantCulture);
            }
            var rows = new List<Row>();
            await using var connection = new SqlConnection(probe.Store.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Store.Command(connection, """
                SELECT TOP (@size) Id, Value, ChangedAtUtc FROM dbo.Customers
                WHERE ChangedAtUtc < @cutoff AND (@from IS NULL OR ChangedAtUtc >= @from)
                    AND (ChangedAtUtc < @cursorDate OR (ChangedAtUtc = @cursorDate AND Id < @cursorId))
                ORDER BY ChangedAtUtc DESC, Id DESC;
                """, ("@size", batchSize), ("@cutoff", window.CutoffUtc.UtcDateTime), ("@from", window.FromUtc?.UtcDateTime),
                ("@cursorDate", cursorDate), ("@cursorId", cursorId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new Row(reader.GetInt32(0), reader.GetString(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc));
                rows.Add(row);
                probe.FetchedIds.Add(row.Id);
            }
            var next = rows.Count == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{rows[^1].ChangedAtUtc.Ticks}|{rows[^1].Id}");
            return new CursorFetchResult<Row>(rows, next);
        }
    }

    internal sealed class BackfillHandler(Probe probe) : IBatchBackfillRecordHandler<Row>
    {
        public Task<bool> ExistsAsync(Row record, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The batch existence capability must be selected.");

        public async Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<Row> records, CancellationToken cancellationToken)
        {
            probe.BatchCalls++;
            var covered = await probe.Target.ExistsBatchAsync(records, cancellationToken).ConfigureAwait(false);
            if (probe.AfterExists is { } afterExists)
            {
                await afterExists(records, covered, cancellationToken).ConfigureAwait(false);
            }
            return covered;
        }

        public async Task<BackfillInsertResult> InsertIfMissingAsync(Row record, CancellationToken cancellationToken)
        {
            probe.InsertCalls++;
            var inserted = await probe.Target.TryInsertIfMissingAsync(record, cancellationToken).ConfigureAwait(false);
            if (!inserted)
            {
                probe.AlreadyCoveredWrites++;
                return BackfillInsertResult.AlreadyCovered;
            }
            if (probe.FailAfterInsertId == record.Id)
            {
                throw new InvalidOperationException("interrupted-after-target-commit");
            }
            return BackfillInsertResult.Applied;
        }
    }

    internal sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    internal sealed class Store(string connectionString)
    {
        internal string ConnectionString { get; } = connectionString;

        [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Private acceptance callers supply fixed SQL, shipped scripts, generated GUID-only database identifiers, or generated parameter names. Every row value is bound through SqlParameter; no caller-provided SQL or identifier is accepted.")]
        internal static SqlCommand Command(SqlConnection connection, string statement, params (string Name, object? Value)[] parameters)
        {
            var command = new SqlCommand(statement, connection) { CommandTimeout = 45 };
            foreach (var (name, value) in parameters)
            {
                var parameter = command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                if (value is DateTime || (value is null && name == "@from"))
                {
                    parameter.SqlDbType = SqlDbType.DateTime2;
                }
            }
            return command;
        }

        internal async Task ExecuteAsync(string statement, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(connection, statement, parameters);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        internal async Task<object?> ScalarAsync(string statement, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(connection, statement, parameters);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        internal async Task<int> CountAsync(string statement, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters) =>
            Convert.ToInt32(await ScalarAsync(statement, cancellationToken, parameters).ConfigureAwait(false), CultureInfo.InvariantCulture);

        internal async Task WaitForCapturedAsync(int expected, CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
            while (await CountAsync("SELECT COUNT(*) FROM cdc.dbo_Customers_CT;", cancellationToken).ConfigureAwait(false) < expected)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new InvalidOperationException($"SQL Server Agent did not capture {expected} rows; no CDC proof was obtained.");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false); // delay-ok: Poll SQL Agent capture; missing expected rows fails after 60s.
            }
        }

        internal Task ApplyCdcAsync(int id, string value, bool deleted, CancellationToken cancellationToken) => ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE dbo.TargetCustomers WITH(UPDLOCK,HOLDLOCK) SET Value=@value,IsDeleted=@deleted,Writes=Writes+1 WHERE Id=@id;
            IF @@ROWCOUNT=0 INSERT dbo.TargetCustomers VALUES(@id,@value,@deleted,1);
            COMMIT;
            """, cancellationToken, ("@id", id), ("@value", value), ("@deleted", deleted));

        internal async Task<bool> TargetMatchesAsync(int id, string value, bool deleted, int writes, CancellationToken cancellationToken) =>
            await CountAsync("SELECT COUNT(*) FROM dbo.TargetCustomers WHERE Id=@id AND Value=@value AND IsDeleted=@deleted AND Writes=@writes;",
                cancellationToken, ("@id", id), ("@value", value), ("@deleted", deleted), ("@writes", writes)).ConfigureAwait(false) == 1;
    }
}
