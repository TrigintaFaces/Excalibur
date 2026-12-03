// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Integration.Tests.Data.DeadLetter;
using Excalibur.Security;
using Excalibur.Security.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.Security;

/// <summary>
/// The SQL Server replay store against a real SQL Server, on the schema script the package ships, with read
/// committed snapshot both off and on: atomic claims, leases and retention on the server's clock, success
/// recorded without the claim, release limited to the caller's own claim, and records that a fresh store
/// instance still sees.
/// </summary>
[Collection(SqlServerDeadLetterTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Security")]
public sealed class SqlServerSignatureReplayStoreShould(SqlServerContainerFixture fixture)
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task GrantExactlyOneOfManyConcurrentClaims(bool readCommittedSnapshot)
	{
		var store = await CreateAsync(readCommittedSnapshot);
		var key = NewKey();

		var claims = await Task.WhenAll(Enumerable.Range(0, 32)
			.Select(_ => store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None).AsTask()));

		claims.Count(static c => c.Outcome == SignatureReplayOutcome.Claimed).ShouldBe(1);
		claims.Count(static c => c.Outcome == SignatureReplayOutcome.InFlight).ShouldBe(31);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AnswerInFlightWhileClaimed_AndAdmitATakeoverOnceTheLeaseLapses(bool readCommittedSnapshot)
	{
		var store = await CreateAsync(readCommittedSnapshot);
		var key = NewKey();

		(await store.TryClaimAsync(key, TimeSpan.FromMilliseconds(400), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Claimed);
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.InFlight);

		await Task.Delay(TimeSpan.FromMilliseconds(900));

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Claimed, "a crashed holder's claim must lapse on the server's clock");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RecordASuccessAfterTheClaimWasTakenOver_AndKeepItAgainstTheNewHoldersRelease(bool readCommittedSnapshot)
	{
		var store = await CreateAsync(readCommittedSnapshot);
		var key = NewKey();

		var slow = await store.TryClaimAsync(key, TimeSpan.FromMilliseconds(400), CancellationToken.None);
		await Task.Delay(TimeSpan.FromMilliseconds(900));
		var takeover = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);
		takeover.Outcome.ShouldBe(SignatureReplayOutcome.Claimed);

		(await store.CompleteAsync(key, slow.Token!, TimeSpan.FromMinutes(5), CancellationToken.None))
			.ShouldBeTrue("completing over another caller's live claim is a double execution and must be reported");
		(await store.ReleaseAsync(key, takeover.Token!, CancellationToken.None)).ShouldBeFalse();

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Consumed, "a success is never undone by another caller's release");
	}

	[Fact]
	public async Task LeaveALiveClaimInPlace_WhenReleasedWithAStaleToken()
	{
		var store = await CreateAsync(readCommittedSnapshot: false);
		var key = NewKey();

		var holder = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);

		(await store.ReleaseAsync(key, "not-the-holder", CancellationToken.None)).ShouldBeFalse();
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.InFlight);

		(await store.ReleaseAsync(key, holder.Token!, CancellationToken.None)).ShouldBeTrue();
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Claimed, "the holder's own release admits a redelivery");
	}

	[Fact]
	public async Task KeepTheConsumedMarkForItsRetention_ThenLetItGo()
	{
		var store = await CreateAsync(readCommittedSnapshot: false);
		var key = NewKey();

		var claim = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);
		(await store.CompleteAsync(key, claim.Token!, TimeSpan.FromMilliseconds(600), CancellationToken.None)).ShouldBeFalse();

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Consumed);
		await Task.Delay(TimeSpan.FromMilliseconds(1200));
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Claimed);
	}

	[Fact]
	public async Task RefuseAReplayFromAFreshStoreInstance_AndReplaceThePerProcessDefault()
	{
		var connectionString = await CreateDatabaseAsync(readCommittedSnapshot: false);
		var first = Build(connectionString);
		var key = NewKey();
		var claim = await first.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);
		_ = await first.CompleteAsync(key, claim.Token!, TimeSpan.FromMinutes(5), CancellationToken.None);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMessageSigning();
		_ = services.AddSqlServerSignatureReplayStore(o => o.ConnectionString = connectionString);
		using var provider = services.BuildServiceProvider();
		var second = provider.GetRequiredService<ISignatureReplayStore>();

		second.ShouldBeOfType<SqlServerSignatureReplayStore>();
		(await second.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Consumed, "another instance, or a restarted one, sees the record");
	}

	[Theory]
	[InlineData("", "dbo", "signature_replay")]
	[InlineData("Server=x", "dbo; DROP TABLE x", "signature_replay")]
	[InlineData("Server=x", "dbo", "signature_replay]")]
	public void RefuseOptionsThatCannotFormAQuery(string connectionString, string schema, string table)
	{
		var result = new SqlServerSignatureReplayStoreOptionsValidator().Validate(null, new SqlServerSignatureReplayStoreOptions
		{
			ConnectionString = connectionString,
			SchemaName = schema,
			TableName = table,
		});

		result.Failed.ShouldBeTrue();
		new SqlServerSignatureReplayStoreOptionsValidator().Validate(null, new SqlServerSignatureReplayStoreOptions
		{
			ConnectionString = "Server=x",
		}).Succeeded.ShouldBeTrue("the defaults are valid");
	}

	private async Task<ISignatureReplayStore> CreateAsync(bool readCommittedSnapshot) =>
		Build(await CreateDatabaseAsync(readCommittedSnapshot));

	private static SqlServerSignatureReplayStore Build(string connectionString) =>
		new(Options.Create(new SqlServerSignatureReplayStoreOptions { ConnectionString = connectionString }));

	// A database of its own, with the snapshot setting under test, on the schema script the package ships.
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test fixture: a generated database name and the shipped script.")]
	private async Task<string> CreateDatabaseAsync(bool readCommittedSnapshot)
	{
		fixture.DockerAvailable.ShouldBeTrue("replay-store evidence requires real SQL Server; never skip.");
		var database = $"replay_{Guid.NewGuid():N}";
		await using (var master = new SqlConnection(fixture.ConnectionString))
		{
			await master.OpenAsync();
			await using var create = master.CreateCommand();
			create.CommandText = $"CREATE DATABASE [{database}]; ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshot ? "ON" : "OFF")};";
			_ = await create.ExecuteNonQueryAsync();
		}

		var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = database }.ConnectionString;
		await using (var connection = new SqlConnection(connectionString))
		{
			await connection.OpenAsync();
			await using var schema = connection.CreateCommand();
			schema.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Scripts", "001_CreateSignatureReplaySchema.sql"));
			_ = await schema.ExecuteNonQueryAsync();
		}

		return connectionString;
	}

	private static string NewKey() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray()));
}
