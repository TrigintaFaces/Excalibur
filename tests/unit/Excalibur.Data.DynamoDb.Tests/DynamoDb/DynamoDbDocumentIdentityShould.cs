// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Data.CloudNative;
using Excalibur.Data.DynamoDb;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.DynamoDb;

/// <summary>
/// What the DynamoDB persistence provider does when a document carries no identity it can store under.
/// </summary>
/// <remarks>
/// The provider used to fall back to <c>Guid.NewGuid()</c>. The write then SUCCEEDED under an id the
/// caller never had, so no later read, replace or delete by the document's own identity could reach it --
/// a row orphaned at the moment it was written and reported to the caller as success. These arms pin the
/// refusal, and the liveness arm pins that an ordinary document is still written.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class DynamoDbDocumentIdentityShould
{
	private sealed class NoIdentity
	{
		public string Name { get; set; } = "no-id-property";
	}

	private sealed class EmptyIdentity
	{
		public string Id { get; set; } = string.Empty;

		public string Name { get; set; } = "empty-id";
	}

	private sealed class Identified
	{
		public string Id { get; set; } = "doc-1";

		public string Name { get; set; } = "has-id";
	}

	/// <summary>SAFETY: a type with no identity property is refused, not given a generated one.</summary>
	[Fact]
	public async Task RefuseADocumentTypeWithNoIdentityProperty()
	{
		var provider = CreateProvider(out _);

		var error = await Should.ThrowAsync<InvalidOperationException>(
			async () => await provider.CreateAsync(new NoIdentity(), new PartitionKey("p"), CancellationToken.None)
				.ConfigureAwait(true)).ConfigureAwait(true);

		// The message must name the offending type: the consumer's remedy is to change that type, and a
		// generic "no identity" message would leave them hunting for which document caused it.
		error.Message.ShouldContain(nameof(NoIdentity));
	}

	/// <summary>
	/// SAFETY: an identity property that is present but empty is equally unaddressable, and it is a
	/// SEPARATE refusal because the remedy differs -- populate the value rather than add a property.
	/// </summary>
	[Fact]
	public async Task RefuseADocumentWhoseIdentityIsEmpty()
	{
		var provider = CreateProvider(out _);

		var error = await Should.ThrowAsync<InvalidOperationException>(
			async () => await provider.CreateAsync(new EmptyIdentity(), new PartitionKey("p"), CancellationToken.None)
				.ConfigureAwait(true)).ConfigureAwait(true);

		error.Message.ShouldContain(nameof(EmptyIdentity));
	}

	/// <summary>
	/// LIVENESS: an ordinary document still reaches the store, under ITS OWN id. Without this arm, a
	/// provider that refused every document would satisfy both refusal arms above and prove nothing.
	/// </summary>
	[Fact]
	public async Task WriteADocumentThatCarriesItsOwnIdentity()
	{
		var provider = CreateProvider(out var client);

		_ = await provider.CreateAsync(new Identified(), new PartitionKey("p"), CancellationToken.None).ConfigureAwait(true);

		A.CallTo(() => client.PutItemAsync(A<PutItemRequest>._, A<CancellationToken>._))
			.MustHaveHappened();
	}

	private static DynamoDbPersistenceProvider CreateProvider(out IAmazonDynamoDB client)
	{
		var fake = A.Fake<IAmazonDynamoDB>();
		A.CallTo(() => fake.PutItemAsync(A<PutItemRequest>._, A<CancellationToken>._))
			.Returns(new PutItemResponse());
		client = fake;

		var options = Options.Create(new DynamoDbOptions { Name = "identity-probe" });

		return new DynamoDbPersistenceProvider(
			fake, options, NullLogger<DynamoDbPersistenceProvider>.Instance);
	}
}
