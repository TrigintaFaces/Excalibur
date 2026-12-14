// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Compliance.Encryption.Decorators;

internal sealed partial class EncryptingOutboxStoreDecorator
{
	/// <summary>
	/// Mediates ordinary (non-transactional) preparation, encrypting the payload before the decorated
	/// store freezes it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>WHY THIS EXISTS, AND WHY WITHHOLDING WAS NOT A SAFE DEFAULT HERE.</b> Capability resolution on
	/// this decorator is deny-by-default, which is right: a forwarded capability hands a caller the
	/// undecorated store and therefore the plaintext this decorator exists to prevent. But the
	/// event-sourced repository stages integration events through <see cref="IOutboxPreparer"/> on the
	/// default strategy, and its start-up validator reads an unresolved capability as one the store does
	/// not have. So withholding this capability did not degrade a feature — it made
	/// <c>AddOutboxEncryption</c> refuse host start-up outright over every store that can prepare, which
	/// is the configuration a consumer with a compliance obligation reaches for first.
	/// </para>
	/// <para>
	/// <b>MEDIATION IS AVAILABLE HERE WITHOUT A NEW CONTRACT, which is what makes this a defect rather
	/// than a limitation.</b> The transactional preparer needs the store's own payload-transform facet,
	/// because its enqueue member serializes a caller object the decorator cannot encode. This member does
	/// not: it accepts an already-encoded <see cref="OutboundMessage"/>, exactly as
	/// <see cref="StageMessageAsync"/> does, so the same encrypt-an-owned-snapshot-then-delegate
	/// transformation applies unchanged. No ordinary payload-transform contract is needed and none is
	/// invented.
	/// </para>
	/// <para>
	/// <b>Nothing plaintext escapes through the handle.</b> <see cref="IPreparedOutboxWrite"/> exposes the
	/// message identifier, the tenant, and the canonical wire bytes — which are the provider's encoding of
	/// what it was given, so they cover the ciphertext. The contract already names ciphertext as part of
	/// what preparing again may change, so an encrypting participant is within it.
	/// </para>
	/// </remarks>
	private sealed class EncryptedOrdinaryPreparation(
		IOutboxPreparer inner,
		EncryptingOutboxStoreDecorator owner) : IOutboxPreparer
	{
		public async ValueTask<IPreparedOutboxStage> PrepareMessageAsync(
			OutboundMessage message,
			DateTimeOffset admissionExpiresAt,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			cancellationToken.ThrowIfCancellationRequested();

			var mode = owner.GetWriteMode();
			if (mode is EncryptionMode.Disabled or EncryptionMode.DecryptOnlyWritePlaintext)
			{
				return await inner.PrepareMessageAsync(message, admissionExpiresAt, cancellationToken)
					.ConfigureAwait(false);
			}

			// An owned snapshot, never a payload temporarily installed on the caller's envelope: the
			// caller may still hold this message and re-submit it, and the admission deadline makes a
			// retry of the same submission expected rather than exceptional.
			var owned = SnapshotMessage(message);
			owned.Payload = await owner
				.EncryptPayloadAsync(owned.Payload, owned.TenantId, cancellationToken)
				.ConfigureAwait(false);

			// The deadline passes through untouched. It participates in canonical submission identity, so
			// a decorator that recomputed it would change that identity across a retry of one submission.
			return await inner.PrepareMessageAsync(owned, admissionExpiresAt, cancellationToken)
				.ConfigureAwait(false);
		}
	}
}
