// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Serialization;
using Excalibur.Inbox.SqlServer;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using System.Text.Json.Serialization;

using Tests.Shared.Helpers;

#pragma warning disable CA1812 // Instantiated by xUnit.
#pragma warning disable CA2100 // Statements below are constants.

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Real SQL Server lock: with the relational inbox and the outbox on one database, the framework's own
/// outbox staging middleware stages through the inbox's transaction, so the processed mark and the emitted
/// rows commit together. A failure after staging leaves neither; a success leaves both.
/// </summary>
[Collection(SqlServerInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
public sealed class InboxAndOutboxCommitTogetherShould : IAsyncLifetime
{
	private const string DatabaseName = "inbox_outbox_atomic";
	private const string HandlerType = "Excalibur.Integration.Tests.Data.Inbox.InboxAndOutboxCommitTogetherShould.Probe";

	private readonly SqlServerInboxStoreContainerFixture _fixture;
	private string _connectionString = string.Empty;

	public InboxAndOutboxCommitTogetherShould(SqlServerInboxStoreContainerFixture fixture) => _fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available - this real-infra lock is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		_connectionString = await ShippedInboxSchema.EnsureDatabaseAndSchemaAsync(
			_fixture.ConnectionString, DatabaseName, CancellationToken.None).ConfigureAwait(false);
		await ShippedInboxSchema.ResetAsync(_connectionString, CancellationToken.None).ConfigureAwait(false);

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches("src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql"))
		{
			await using var command = new SqlCommand(batch, connection);
			_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		}

		await using var clear = new SqlCommand("DELETE FROM dbo.OutboxMessages;", connection);
		_ = await clear.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	[Fact]
	public async Task LeaveNeitherTheProcessedMarkNorTheOutboxRow_WhenTheDispatchFailsAfterStaging()
	{
		await using var provider = BuildProvider();
		var messageId = Guid.NewGuid().ToString();

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => DispatchAsync(provider, messageId, failAfterStaging: true));
		failure.Message.ShouldStartWith("a later stage of the same dispatch fails", Case.Sensitive,
			"the arrangement must reach the failure after staging, not fail earlier for another reason");

		(await OutboxRowCountAsync().ConfigureAwait(false))
			.ShouldBe(0, "the emitted row was staged in the inbox transaction, which rolled back");
		(await Inbox(provider).IsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("the failed delivery must stay redeliverable");
	}

	[Fact]
	public async Task CommitTheProcessedMarkAndTheOutboxRowTogether_WhenTheDispatchSucceeds()
	{
		await using var provider = BuildProvider();
		var messageId = Guid.NewGuid().ToString();

		(await DispatchAsync(provider, messageId, failAfterStaging: false).ConfigureAwait(false)).Succeeded.ShouldBeTrue();

		(await OutboxRowCountAsync().ConfigureAwait(false)).ShouldBe(1);
		(await Inbox(provider).IsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
	}

	private static IInboxStore Inbox(IServiceProvider provider) => provider.GetRequiredService<IInboxStore>();

	private static IOutboxStore Outbox(IServiceProvider provider) =>
		provider.GetKeyedService<IOutboxStore>("default") ?? provider.GetRequiredService<IOutboxStore>();

	private static async Task<IMessageResult> DispatchAsync(IServiceProvider provider, string messageId, bool failAfterStaging)
	{
		var outbox = Outbox(provider);
		(outbox.GetService(typeof(ITransactionalOutboxPreparer)) is not null).ShouldBeTrue(
			"precondition: the registered SQL Server outbox must offer transactional preparation");
		var inbox = new InboxMiddleware(
			Microsoft.Extensions.Options.Options.Create(new InboxConfigurationOptions { Enabled = true }),
			Inbox(provider),
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));
		var staging = new OutboxStagingMiddleware(
			Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true }),
			outbox, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);

		var context = new MessageContext { MessageId = messageId };

		// The handler emits one message the way the framework's outbox writer does: into the staging
		// middleware's per-dispatch outbox context.
		DispatchRequestDelegate handler = (_, ctx, _) =>
		{
			(ctx.GetInboxTransactionScope() is SqlInboxTransactionScope).ShouldBeTrue(
				"precondition: the relational inbox must hand the dispatch its transaction");
			var outboxContext = ctx.GetItem<object>("OutboxContext")!;
			_ = outboxContext.GetType().GetMethod("AddOutboundMessage")!
				.Invoke(outboxContext, [new Emitted("hello"), "destination", null]);
			return new ValueTask<IMessageResult>(MessageResult.Success());
		};

		return await inbox.InvokeAsync(new Probe(), context, async (m, ctx, ct) =>
		{
			var staged = await staging.InvokeAsync(m, ctx, handler, ct).ConfigureAwait(false);
			if (failAfterStaging)
			{
				throw new InvalidOperationException("a later stage of the same dispatch fails after the outbox rows were staged");
			}

			return staged;
		}, CancellationToken.None).ConfigureAwait(false);
	}

	private ServiceProvider BuildProvider()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		// The two stores' own registrations, pointed at ONE database.
		_ = services.AddSqlServerInboxStore(options =>
		{
			options.ConnectionString = _connectionString;
			options.SchemaName = "dbo";
			options.TableName = "inbox_messages";
		});
		// Generated header metadata: the reflection-metadata registration offers no transactional preparation.
		_ = services.AddSqlServerOutboxStore(
			new Excalibur.Outbox.OutboxMetadataSerialization(o => new InboxOutboxHeaderJsonContext(o)),
			options => options.ConnectionString = _connectionString);
		return services.BuildServiceProvider();
	}

	private async Task<int> OutboxRowCountAsync()
	{
		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.OutboxMessages;", connection);
		return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
	}

	[MessageName(HandlerType)]
	internal sealed class Probe : IDispatchMessage;

	internal sealed record Emitted(string Value) : IIntegrationEvent;
}

// The header value types the outbox staging middleware writes.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(DateTimeOffset))]
internal sealed partial class InboxOutboxHeaderJsonContext : JsonSerializerContext;
