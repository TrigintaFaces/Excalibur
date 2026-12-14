// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Compliance.Encryption;
using Excalibur.Dispatch;
using Excalibur.Outbox.InMemory;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Compliance.Tests.Encryption.Decorators;

/// <summary>
/// The keyed store a host actually resolves after <c>AddOutboxEncryption</c> offers ordinary preparation,
/// and the payload it prepares is encrypted.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS A SEPARATE FILE FROM THE DECORATOR'S OWN ARMS. Those arms construct the decorator directly
/// over a faked inner store, which proves the mediation and leaves one link untested: that the object a
/// host resolves from the container after <c>AddOutboxEncryption</c> is in fact the mediating decorator.
/// <c>AddOutboxEncryption</c> replaces the keyed descriptors in place, so what a consumer resolves is not
/// the store they registered — and a defect in that substitution would pass every arm built on a
/// hand-constructed decorator.
/// </para>
/// <para>
/// WHAT THIS ARM DOES NOT COVER, stated so it is not read as more than it is. It does not run the
/// event-sourced repository's start-up validator; that validator is internal to its own package and its
/// behaviour over a store that offers or withholds this capability is already pinned by two arms in
/// <c>EventuallyConsistentStagingCapabilityShould</c>. The chain is: the container hands out a decorator
/// that offers ordinary preparation (here) and the validator admits a store that offers it (there). The
/// link that was previously exercised by NOTHING is the first one, because every staging arm in the
/// repository composes the validator with a BARE store.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Encryption")]
public sealed class AnEncryptedOutboxResolvedFromTheContainerCanPrepareShould
{
	private const string TestPlaintext = "test-payment-payload";

	[Fact]
	public async Task Offer_ordinary_preparation_on_the_store_a_host_resolves()
	{
		var builder = Host.CreateApplicationBuilder();
		builder.Logging.ClearProviders();
		builder.Services.AddDevEncryption();
		builder.Services.AddInMemoryOutboxStore();
		builder.Services.AddOutboxEncryption();

		using var host = builder.Build();

		// Started, not merely built: the encryption provider registry's primary is configured during
		// start-up, which is also when the staging-capability validator runs under ValidateOnStart.
		await host.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// The keyed "default" store is precisely what the event-sourced repository factory is handed, and
		// what the staging-capability validator probes under ValidateOnStart.
		var resolved = host.Services.GetRequiredKeyedService<IOutboxStore>("default");

		var capability = resolved.GetService(typeof(IOutboxPreparer));

		// ShouldNotBeNull before ShouldBeAssignableTo: the latter does not fail on a null actual, so an
		// arm written with it alone passes against the very defect this file exists to detect.
		capability.ShouldNotBeNull(
			"a host on the default staging strategy is refused at start-up when this resolves null, so an "
			+ "encrypted outbox made the application unstartable over any store that can prepare.");
		_ = capability.ShouldBeAssignableTo<IOutboxPreparer>();

		// And it must be the MEDIATING capability, not the inner store's. Forwarding would make the host
		// start and stage plaintext, which is strictly worse than refusing to start.
		var prepared = await ((IOutboxPreparer)capability).PrepareMessageAsync(
			new OutboundMessage("payment-instructed", Encoding.UTF8.GetBytes(TestPlaintext), "bank-queue")
			{
				Id = "row-1",
				TenantId = "tenant-a"
			},
			DateTimeOffset.UtcNow.AddMinutes(5),
			CancellationToken.None).ConfigureAwait(false);

		Encoding.UTF8.GetString(prepared.GetCanonicalWireBytes()).ShouldNotContain(
			TestPlaintext,
			Case.Sensitive,
			"the prepared submission's canonical representation is what the provider persists, so plaintext "
			+ "here is plaintext at rest through a store the consumer asked to encrypt.");

		await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public void Withhold_ordinary_preparation_when_the_registered_store_cannot_prepare()
	{
		// The liveness boundary at container level: encryption must not manufacture a capability the
		// underlying store does not have. Without this, returning a wrapper unconditionally would pass the
		// arm above and let a host start that then throws at its first save.
		var builder = Host.CreateApplicationBuilder();
		builder.Logging.ClearProviders();
		builder.Services.AddDevEncryption();
		builder.Services.AddKeyedSingleton<IOutboxStore>("default", (_, _) => new PreparationlessOutboxStore());
		builder.Services.AddOutboxEncryption();

		using var host = builder.Build();

		host.Services.GetRequiredKeyedService<IOutboxStore>("default")
			.GetService(typeof(IOutboxPreparer))
			.ShouldBeNull(
				"the decorated store cannot prepare, so there is nothing to mediate; a non-null capability "
				+ "here would be a promise the operation will be performed when it cannot be.");
	}

	/// <summary>A store that offers no capability at all, standing in for a provider that cannot prepare.</summary>
	private sealed class PreparationlessOutboxStore : IOutboxStore
	{
		public object? GetService(Type serviceType) => null;

		public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IEnumerable<OutboundMessage>>([]);

		public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}
}
