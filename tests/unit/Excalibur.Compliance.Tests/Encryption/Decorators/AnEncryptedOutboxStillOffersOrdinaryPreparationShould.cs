// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Encryption.Decorators;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Encryption.Decorators;

/// <summary>
/// An encrypted outbox mediates <see cref="IOutboxPreparer"/> rather than withholding it, so an
/// event-sourced host on the default eventually-consistent staging strategy can start.
/// </summary>
/// <remarks>
/// <para>
/// WHAT WENT WRONG WITHOUT THIS. The decorator mediated the transactional preparer and not the ordinary
/// one, so the ordinary probe fell through to the deny-by-default null. The staging-capability validator
/// reads that null as "the store does not offer preparation" and refuses the host under
/// <c>ValidateOnStart</c>. So a consumer who called <c>AddOutboxEncryption</c> over a store that DOES
/// offer ordinary preparation could not start their application at all — and encryption over the outbox
/// is exactly the configuration a regulated consumer reaches for.
/// </para>
/// <para>
/// WHY ELEVEN GREEN ARMS DID NOT SEE IT. Every per-store staging arm composes the validator with a BARE
/// store. Nothing composed it with a decorator, which is what a consumer who opts into encryption
/// actually gets, so the decorated composition was exercised by nothing. That is why the arms below are
/// about the composition and not about another store.
/// </para>
/// <para>
/// MEDIATION, NOT FORWARDING, IS THE PROPERTY — and this is the distinction the arms are built around.
/// Simply naming <see cref="IOutboxPreparer"/> as forwardable would make the host start and hand the
/// caller the undecorated store's preparer, which stages PLAINTEXT through the very object that promised
/// to encrypt it. <see cref="IsolatingOutboxStoreDecorator"/> exists to make that inexpressible. So the
/// arm that matters asserts the prepared submission's canonical wire bytes do NOT contain the plaintext;
/// an arm asserting only that the capability resolves would pass against the bypass.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnEncryptedOutboxStillOffersOrdinaryPreparationShould
{
	private const string Secret = "patient-4417-diagnosis-confidential";

	[Fact]
	public void Offer_ordinary_preparation_when_the_decorated_store_offers_it()
	{
		var harness = new Harness();

		// ShouldNotBeNull FIRST, deliberately: Shouldly's ShouldBeAssignableTo<T> does NOT fail on a null
		// actual, so an arm written with it alone passes against the defect it exists to detect. Measured
		// on this very arm before the fix landed.
		var capability = harness.Sut.GetService(typeof(IOutboxPreparer));

		capability.ShouldNotBeNull(
			"a host on the default staging strategy is refused at start-up when this resolves null, so "
			+ "withholding it makes AddOutboxEncryption unusable over any store that can prepare.");
		_ = capability.ShouldBeAssignableTo<IOutboxPreparer>();
	}

	[Fact]
	public async Task Encrypt_the_payload_it_prepares_rather_than_forwarding_the_plaintext_preparer()
	{
		// THE ARM THAT SEPARATES A FIX FROM A BYPASS. Forwarding the inner preparer would satisfy the arm
		// above and stage plaintext.
		var harness = new Harness();
		var preparer = (IOutboxPreparer)harness.Sut.GetService(typeof(IOutboxPreparer))!;

		var prepared = await preparer.PrepareMessageAsync(
			Message(), DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None).ConfigureAwait(false);

		harness.PreparedPayload.ShouldNotBeNull("the inner preparer was never reached");
		Encoding.UTF8.GetString(harness.PreparedPayload).ShouldNotContain(
			Secret,
			Case.Sensitive,
			"the payload handed to the decorated store's preparer is still plaintext, so preparation "
			+ "bypasses the encryption the decorator exists to apply.");

		Encoding.UTF8.GetString(prepared.GetCanonicalWireBytes()).ShouldNotContain(
			Secret,
			Case.Sensitive,
			"the prepared handle's canonical wire representation is what gets persisted, so plaintext here "
			+ "is plaintext at rest.");
	}

	[Fact]
	public async Task Leave_the_callers_envelope_untouched_while_preparing()
	{
		// The decorator encrypts an OWNED snapshot on every other write path. Preparation must not be the
		// one path that mutates a caller-owned envelope, which a caller may still hold and re-submit.
		var harness = new Harness();
		var preparer = (IOutboxPreparer)harness.Sut.GetService(typeof(IOutboxPreparer))!;
		var caller = Message();

		_ = await preparer.PrepareMessageAsync(
			caller, DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None).ConfigureAwait(false);

		Encoding.UTF8.GetString(caller.Payload).ShouldBe(
			Secret, "the caller's own envelope was mutated in place.");
	}

	[Fact]
	public async Task Pass_the_admission_deadline_through_unchanged()
	{
		// The deadline is part of submission identity and must survive mediation: a decorator that
		// recomputed or dropped it would change admission identity across a retry.
		var harness = new Harness();
		var preparer = (IOutboxPreparer)harness.Sut.GetService(typeof(IOutboxPreparer))!;
		var deadline = DateTimeOffset.UtcNow.AddMinutes(7);

		var prepared = await preparer.PrepareMessageAsync(
			Message(), deadline, CancellationToken.None).ConfigureAwait(false);

		harness.PreparedDeadline.ShouldBe(deadline);
		prepared.AdmissionExpiresAt.ShouldBe(deadline);
	}

	[Fact]
	public async Task Stage_plaintext_through_preparation_when_encryption_is_disabled()
	{
		// Liveness for the mode gate, matching every other write path on this decorator. Without it, an
		// implementation that encrypted unconditionally would pass every arm above and break a host that
		// registered encryption and disabled it.
		var harness = new Harness(EncryptionMode.Disabled);
		var preparer = (IOutboxPreparer)harness.Sut.GetService(typeof(IOutboxPreparer))!;

		_ = await preparer.PrepareMessageAsync(
			Message(), DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None).ConfigureAwait(false);

		Encoding.UTF8.GetString(harness.PreparedPayload!).ShouldBe(Secret);
	}

	[Fact]
	public void Withhold_ordinary_preparation_when_the_decorated_store_does_not_offer_it()
	{
		// The other side of the guard, and the one that keeps the fix honest: a view over nothing is worse
		// than a null, because a caller reads a non-null capability as a promise the operation will be
		// performed. Without this arm, returning a wrapper unconditionally would pass everything above.
		var harness = new Harness(offerInnerPreparer: false);

		harness.Sut.GetService(typeof(IOutboxPreparer)).ShouldBeNull(
			"the decorated store cannot prepare, so there is nothing to mediate and the host must still be "
			+ "refused rather than handed a preparer that cannot work.");
	}

	private static OutboundMessage Message() => new()
	{
		Id = Guid.NewGuid().ToString("N"),
		MessageType = "PatientDiagnosed",
		Payload = Encoding.UTF8.GetBytes(Secret),
		TenantId = "tenant-a",
		CreatedAt = DateTimeOffset.UtcNow
	};

	private sealed class Harness
	{
		internal Harness(
			EncryptionMode mode = EncryptionMode.EncryptAndDecrypt,
			bool offerInnerPreparer = true)
		{
			var keys = new InMemoryKeyManagementProvider(
				NullLogger<InMemoryKeyManagementProvider>.Instance,
				new InMemoryKeyManagementOptions { AutoGenerateDefaultKey = true });
			var real = new AesGcmEncryptionProvider(keys, NullLogger<AesGcmEncryptionProvider>.Instance);

			var registry = A.Fake<IEncryptionProviderRegistry>();
			A.CallTo(() => registry.GetPrimary()).Returns(real);
			A.CallTo(() => registry.FindDecryptionProvider(A<EncryptedData>._)).Returns(real);

			var innerPreparer = A.Fake<IOutboxPreparer>();
			A.CallTo(() => innerPreparer.PrepareMessageAsync(
					A<OutboundMessage>._, A<DateTimeOffset>._, A<CancellationToken>._))
				.ReturnsLazily((OutboundMessage message, DateTimeOffset expiry, CancellationToken _) =>
				{
					// What the inner store was actually handed. The whole question is whether this is the
					// caller's plaintext or the decorator's ciphertext.
					PreparedPayload = message.Payload;
					PreparedDeadline = expiry;

					var stage = A.Fake<IPreparedOutboxStage>();
					A.CallTo(() => stage.AdmissionExpiresAt).Returns(expiry);
					A.CallTo(() => stage.MessageId).Returns(message.Id);
					A.CallTo(() => stage.TenantId).Returns(message.TenantId);
					// A faithful stand-in: a real provider's canonical bytes cover the payload it was given.
					A.CallTo(() => stage.GetCanonicalWireBytes()).ReturnsLazily(() => message.Payload);
					return new ValueTask<IPreparedOutboxStage>(stage);
				});

			var inner = A.Fake<IOutboxStore>();
			A.CallTo(() => inner.GetService(A<Type>._)).ReturnsLazily((Type type) =>
				type == typeof(IOutboxPreparer) && offerInnerPreparer
					? innerPreparer
					: type.IsInstanceOfType(inner) ? inner : null);

			Sut = new EncryptingOutboxStoreDecorator(
				inner, registry, Options.Create(new EncryptionOptions { Mode = mode }));
		}

		internal EncryptingOutboxStoreDecorator Sut { get; }

		internal byte[]? PreparedPayload { get; private set; }

		internal DateTimeOffset PreparedDeadline { get; private set; }
	}
}
