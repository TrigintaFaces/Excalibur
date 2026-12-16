// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data.Common;
using Excalibur.Data.DataProcessing;

namespace Excalibur.Data.Tests.DataProcessing;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Backfill")]
public sealed class BackfillTaskPersistenceShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadPersistedWindowTogetherWithProgressUsingSequentialAccess(bool bounded)
    {
        using var table = QueueRows();
        var operation = Guid.NewGuid();
        var cutoff = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? from = bounded ? cutoff.AddMonths(-2) : null;
        table.Rows.Add(Guid.NewGuid(), cutoff.AddHours(1), "Processor", 1, 5, 12L, DBNull.Value, "resume",
            operation, cutoff, (object?)from ?? DBNull.Value);
        using var source = table.CreateDataReader();
        using var reader = SequentialReader(source);
        reader.Read().ShouldBeTrue();
        var task = SqlDataTaskClaim.ReadTask(reader);
        task.BackfillWindow.ShouldBe(new BackfillWindow(operation, cutoff, from));
        task.CompletedCount.ShouldBe(12);
        task.ProcessedCursor.ShouldBe("resume");
        task.Attempts.ShouldBe(1);
    }

    [Fact]
    public void PreserveLegacyTaskWithNullWindow()
    {
        using var table = QueueRows();
        table.Rows.Add(Guid.NewGuid(), DateTimeOffset.UtcNow, "Processor", 0, 3, 0L, DBNull.Value, DBNull.Value,
            DBNull.Value, DBNull.Value, DBNull.Value);
        using var source = table.CreateDataReader();
        using var reader = SequentialReader(source);
        reader.Read().ShouldBeTrue();
        SqlDataTaskClaim.ReadTask(reader).BackfillWindow.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectPartialPersistedWindowInsteadOfRunningUnrestricted(bool missingIdentity)
    {
        using var table = QueueRows();
        table.Rows.Add(Guid.NewGuid(), DateTimeOffset.UtcNow, "Processor", 0, 3, 0L, DBNull.Value, DBNull.Value,
            missingIdentity ? DBNull.Value : Guid.NewGuid(), missingIdentity ? DateTimeOffset.UtcNow : DBNull.Value, DBNull.Value);
        using var source = table.CreateDataReader();
        using var reader = SequentialReader(source);
        reader.Read().ShouldBeTrue();
        var failure = Should.Throw<InvalidOperationException>(() => SqlDataTaskClaim.ReadTask(reader));
        failure.Message.ShouldContain(missingIdentity ? "bounds but no operation identity" : "no cutoff");
    }

    [Fact]
    public async Task KeepExistingCustomOrchestrationImplementationsCompatibleAndFailBackfillExplicitly()
    {
        IDataOrchestrationManager manager = new LegacyManager();
        (await manager.AddDataTaskForRecordTypeAsync("Legacy", CancellationToken.None)).ShouldNotBe(Guid.Empty);
        Should.Throw<NotSupportedException>(() => manager.AddDataTaskForRecordTypeAsync("Legacy",
            new BackfillWindow(Guid.NewGuid(), DateTimeOffset.UtcNow), CancellationToken.None));
    }

    private static DataTable QueueRows()
    {
        var table = new DataTable();
        table.Columns.Add("DataTaskId", typeof(Guid));
        table.Columns.Add("CreatedAt", typeof(DateTimeOffset));
        table.Columns.Add("RecordType", typeof(string));
        table.Columns.Add("Attempts", typeof(int));
        table.Columns.Add("MaxAttempts", typeof(int));
        table.Columns.Add("CompletedCount", typeof(long));
        table.Columns.Add("FetchCursor", typeof(string));
        table.Columns.Add("ProcessedCursor", typeof(string));
        table.Columns.Add("BackfillOperationId", typeof(Guid));
        table.Columns.Add("BackfillCutoffUtc", typeof(DateTimeOffset));
        table.Columns.Add("BackfillFromUtc", typeof(DateTimeOffset));
        return table;
    }

    private static DbDataReader SequentialReader(DbDataReader source)
    {
        var reader = A.Fake<DbDataReader>();
        var lastOrdinal = -1;
        void Advance(int ordinal)
        {
            if (ordinal < lastOrdinal)
            {
                throw new InvalidOperationException($"SequentialAccess cannot read column {ordinal} after column {lastOrdinal}.");
            }
            lastOrdinal = ordinal;
        }

        A.CallTo(() => reader.Read()).ReturnsLazily(() => { lastOrdinal = -1; return source.Read(); });
        A.CallTo(() => reader.IsDBNull(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.IsDBNull(ordinal); });
        A.CallTo(() => reader.GetGuid(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.GetGuid(ordinal); });
        A.CallTo(() => reader.GetFieldValue<DateTimeOffset>(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.GetFieldValue<DateTimeOffset>(ordinal); });
        A.CallTo(() => reader.GetString(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.GetString(ordinal); });
        A.CallTo(() => reader.GetInt32(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.GetInt32(ordinal); });
        A.CallTo(() => reader.GetInt64(A<int>._)).ReturnsLazily((int ordinal) =>
        { Advance(ordinal); return source.GetInt64(ordinal); });
        return reader;
    }

    private sealed class LegacyManager : IDataOrchestrationManager
    {
        public Task<Guid> AddDataTaskForRecordTypeAsync(string recordType, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public ValueTask ProcessDataTasksAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
