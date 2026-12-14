// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Excalibur.Data;
using Excalibur.Data.DataProcessing;
using Excalibur.Data.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.BackfillVerification;

internal static partial class SqlServerCdcBackfillCutoverExercise
{
    private const int CostRecordCount = 128;

    private static async Task<int> VerifyCostAsync(Store store, BackfillWindow sharedWindow, CancellationToken cancellationToken)
    {
        await store.ExecuteAsync("""
            CREATE TABLE dbo.CostSource(Id int NOT NULL PRIMARY KEY, Value nvarchar(80) NOT NULL, ChangedAtUtc datetime2(7) NOT NULL);
            CREATE TABLE dbo.CostTarget(Id int NOT NULL PRIMARY KEY, Value nvarchar(80) NOT NULL DEFAULT N'', Writes int NOT NULL DEFAULT 1, IsDeleted bit NOT NULL DEFAULT 0);
            WITH Numbers AS (SELECT 1 AS Id UNION ALL SELECT Id+1 FROM Numbers WHERE Id<128)
                INSERT dbo.CostSource SELECT Id,CONCAT(N'value-',Id),@date FROM Numbers OPTION(MAXRECURSION 128);
            """, cancellationToken, ("@date", sharedWindow.CutoffUtc.AddDays(-1).UtcDateTime)).ConfigureAwait(false);
        var checks = 0;
        foreach (var allCovered in new[] { true, false })
        {
            // Warm both paths; source/target setup, enqueue and verification stay outside the measurement.
            checks += await RunCostAsync(store, sharedWindow, useBatch: false, allCovered, pair: -1, cancellationToken).ConfigureAwait(false);
            checks += await RunCostAsync(store, sharedWindow, useBatch: true, allCovered, pair: -1, cancellationToken).ConfigureAwait(false);
            for (var pair = 0; pair < 3; pair++)
            {
                var batchFirst = pair % 2 != 0;
                checks += await RunCostAsync(store, sharedWindow, batchFirst, allCovered, pair, cancellationToken).ConfigureAwait(false);
                checks += await RunCostAsync(store, sharedWindow, !batchFirst, allCovered, pair, cancellationToken).ConfigureAwait(false);
            }
        }
        return checks;
    }

    [SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "This bounded comparison must compose and measure the same real task manager, scoped DataProcessor and SQL target for both lookup strategies, then verify their results.")]
    private static async Task<int> RunCostAsync(Store store, BackfillWindow sharedWindow, bool useBatch,
        bool allCovered, int pair, CancellationToken cancellationToken)
    {
        await store.ExecuteAsync("""
            TRUNCATE TABLE dbo.CostTarget;
            INSERT dbo.CostTarget(Id,Value,Writes) SELECT Id,Value,1 FROM dbo.CostSource WHERE @all=1 OR Id%2=0;
            """, cancellationToken, ("@all", allCovered)).ConfigureAwait(false);
        var window = new BackfillWindow(Guid.NewGuid(), sharedWindow.CutoffUtc, sharedWindow.FromUtc);
        var target = await SqlServerBackfillStore<CostRow>.CreateAsync(() => new SqlConnection(store.ConnectionString),
            new SqlServerBackfillOptions<CostRow>("dbo", "CostTarget", "IsDeleted",
                [new("Id", SqlDbType.Int, static row => row.Id)],
                [new("Value", SqlDbType.NVarChar, static row => row.Value, size: 80)]), cancellationToken).ConfigureAwait(false);
        var probe = new CostProbe(store, window, target);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddSingleton(probe);
        services.AddDataProcessing(builder => builder.ConnectionFactory(() => new SqlConnection(store.ConnectionString)).AddProcessor<CostProcessor>());
        if (useBatch)
        {
            services.AddBackfillRecordHandler<CostBatchHandler, CostRow>();
        }
        else
        {
            services.AddBackfillRecordHandler<CostScalarHandler, CostRow>();
        }
        services.AddSingleton<IOptions<DataProcessingOptions>>(Options.Create(new DataProcessingOptions
        {
            ProducerBatchSize = CostRecordCount,
            ConsumerBatchSize = 32,
            QueueSize = CostRecordCount,
        }));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IDataOrchestrationManager>();
        var taskId = await manager.AddDataTaskForRecordTypeAsync("CdcBackfillCost", window, cancellationToken).ConfigureAwait(false);

        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        await manager.ProcessDataTasksAsync(cancellationToken).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        Require(probe.Accounted == CostRecordCount && probe.Fetched == CostRecordCount && probe.ObservedWindow,
            "The SQL cost comparison did not process the same complete source/window.");
        Require(useBatch ? probe.ExistsCalls > 0 && probe.ExistsCalls < CostRecordCount : probe.ExistsCalls == CostRecordCount,
            "The SQL cost comparison did not distinguish scalar N lookups from batch K lookups.");
        Require(!useBatch || probe.BatchSizes.Sum() == CostRecordCount, "Batch existence omitted or duplicated an input position.");
        var expectedInserts = allCovered ? 0 : CostRecordCount / 2;
        Require(probe.InsertCalls == expectedInserts && probe.Applied == expectedInserts && probe.AlreadyCovered == 0,
            "The SQL cost modes attempted different missing-only work.");
        Require(await store.CountAsync("""
            SELECT COUNT(*) FROM dbo.CostTarget t JOIN dbo.CostSource s ON t.Id=s.Id
                WHERE t.Value=s.Value AND t.Writes=1 AND t.IsDeleted=0;
            """, cancellationToken).ConfigureAwait(false) == CostRecordCount, "SQL cost processing changed the logical target result.");
        Require(await store.CountAsync("SELECT COUNT(*) FROM DataProcessor.DataTaskRequests WHERE DataTaskId=@id;", cancellationToken,
            ("@id", taskId)).ConfigureAwait(false) == 0, "SQL cost processing did not complete its durable task.");
        if (pair >= 0)
        {
            // These are handler calls and input batches, not observations of the helper's internal SQL commands.
            // Allocation is process-wide across the awaited operation; startup schema validation is outside it.
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"CDC_BACKFILL_COST mode={(useBatch ? "batch" : "scalar")} population={(allCovered ? "all-covered" : "half-covered")} pair={pair} records={CostRecordCount} existsHandlerCalls={probe.ExistsCalls} insertHandlerCalls={probe.InsertCalls} applied={probe.Applied} alreadyCovered={probe.AlreadyCovered} accounted={probe.Accounted} elapsedMs={elapsed.TotalMilliseconds:F3} allocatedBytes={allocated} handlerBatchSizes=[{string.Join(',', probe.BatchSizes)}]"));
        }
        return 6;
    }

    internal sealed record CostRow(int Id, string Value);

    internal sealed class CostProbe(Store store, BackfillWindow window, SqlServerBackfillStore<CostRow> target)
    {
        internal Store Store { get; } = store;
        internal BackfillWindow Window { get; } = window;
        internal SqlServerBackfillStore<CostRow> Target { get; } = target;
        internal int Fetched { get; set; }
        internal bool ObservedWindow { get; set; }
        internal long Accounted { get; set; }
        internal int ExistsCalls { get; set; }
        internal int InsertCalls { get; set; }
        internal int Applied { get; set; }
        internal int AlreadyCovered { get; set; }
        internal List<int> BatchSizes { get; } = [];
    }

    [DataTaskRecordType("CdcBackfillCost")]
    internal sealed class CostProcessor(IHostApplicationLifetime lifetime, IOptions<DataProcessingOptions> options,
        IServiceProvider services, ILogger<CostProcessor> logger, CostProbe probe)
        : DataProcessor<CostRow>(lifetime, options, services, logger), IBackfillRecordFetcher<CostRow>, IBackfillDataProcessor
    {
        public override Task<CursorFetchResult<CostRow>> FetchBatchAsync(string? cursor, int batchSize, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The cost run must preserve its historical window.");

        async Task<long> IBackfillDataProcessor.RunBackfillAsync(BackfillWindow window, long completedCount, string? processedCursor,
            UpdateCompletedCount updateCompletedCount, CancellationToken cancellationToken)
        {
            var count = await base.RunBackfillAsync(window, completedCount, processedCursor, updateCompletedCount, cancellationToken).ConfigureAwait(false);
            probe.Accounted = count;
            return count;
        }

        public async Task<CursorFetchResult<CostRow>> FetchBatchAsync(BackfillWindow window, string? cursor, int batchSize, CancellationToken cancellationToken)
        {
            Require(window == probe.Window && cursor is null && batchSize == CostRecordCount, "The cost run changed window or batch size.");
            probe.ObservedWindow = true;
            await using var connection = new SqlConnection(probe.Store.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Store.Command(connection, """
                SELECT TOP (@size) Id,Value FROM dbo.CostSource
                WHERE ChangedAtUtc < @cutoff AND (@from IS NULL OR ChangedAtUtc >= @from) ORDER BY ChangedAtUtc DESC,Id DESC;
                """, ("@size", batchSize), ("@cutoff", window.CutoffUtc.UtcDateTime), ("@from", window.FromUtc?.UtcDateTime));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<CostRow>(CostRecordCount);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new CostRow(reader.GetInt32(0), reader.GetString(1)));
            }
            probe.Fetched += rows.Count;
            return new CursorFetchResult<CostRow>(rows, null);
        }
    }

    internal abstract class CostHandler(CostProbe probe) : IBackfillRecordHandler<CostRow>
    {
        protected CostProbe State { get; } = probe;

        public async Task<bool> ExistsAsync(CostRow record, CancellationToken cancellationToken)
        {
            State.ExistsCalls++;
            return await State.Target.ExistsAsync(record, cancellationToken).ConfigureAwait(false);
        }

        public async Task<BackfillInsertResult> InsertIfMissingAsync(CostRow record, CancellationToken cancellationToken)
        {
            State.InsertCalls++;
            var inserted = await State.Target.TryInsertIfMissingAsync(record, cancellationToken).ConfigureAwait(false);
            if (inserted)
            {
                State.Applied++;
                return BackfillInsertResult.Applied;
            }
            State.AlreadyCovered++;
            return BackfillInsertResult.AlreadyCovered;
        }
    }

    internal sealed class CostScalarHandler(CostProbe probe) : CostHandler(probe);

    internal sealed class CostBatchHandler(CostProbe probe) : CostHandler(probe), IBatchBackfillRecordHandler<CostRow>
    {
        public async Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<CostRow> records, CancellationToken cancellationToken)
        {
            State.ExistsCalls++;
            State.BatchSizes.Add(records.Count);
            return await State.Target.ExistsBatchAsync(records, cancellationToken).ConfigureAwait(false);
        }
    }
}
