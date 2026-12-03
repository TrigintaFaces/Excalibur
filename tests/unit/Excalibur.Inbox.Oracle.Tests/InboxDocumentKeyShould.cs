// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Inbox;

using Shouldly;

namespace Excalibur.Inbox.Oracle.Tests;

/// <summary>
/// Locks that the document-store inbox key is injective, and that it is the one composition the package
/// claims rather than a second scheme.
/// </summary>
/// <remarks>
/// <para>
/// This key realises the inbox's D1 sub-guarantee -- for a given (MessageId, HandlerType[, TenantId]) at
/// most one transaction ever commits the processed transition -- for the stores addressed by a single
/// document id. The terms are CALLER DATA, so the composition has to be injective: distinct triples must
/// never render the same key.
/// </para>
/// <para>
/// <b>The failure is silent and lands on the success path.</b> A plain join is ambiguous when the
/// separator can occur inside a term: tenant <c>acme</c> with message <c>corp_42</c> and tenant
/// <c>acme_corp</c> with message <c>42</c> both render <c>acme_corp_42</c>. Because this is a
/// deduplication key, the collision never surfaces as an error -- the second message reads as already
/// seen and is dropped. An inbox exists to not drop messages.
/// </para>
/// <para>
/// <b>This type had no test references at all before these arms.</b> It is guarantee-critical for two
/// shipped providers and the composition was verified by reading it. That is the gap these close, and it
/// is why the arms assert the PROPERTY (distinct triples, distinct keys) rather than any particular
/// rendering -- a rendering assertion would have to change every time the encoding does, and would not
/// have caught the ambiguity it exists to prevent.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
public sealed class InboxDocumentKeyShould
{
	/// <summary>
	/// SAFETY: the separator-straddling pair the type's own docs name must not collide.
	/// </summary>
	/// <remarks>
	/// This is the exact example in the type's remarks. Replace the composition with a plain join on any
	/// single separator and this arm reddens.
	/// </remarks>
	[Fact]
	public void NotCollideWhenATermStraddlesTheSeparator()
	{
		var first = InboxDocumentKey.Compose("acme", "corp_42", "Handler");
		var second = InboxDocumentKey.Compose("acme_corp", "42", "Handler");

		first.ShouldNotBe(
			second,
			"tenant 'acme' with message 'corp_42' and tenant 'acme_corp' with message '42' are different "
			+ "messages. A plain join renders both identically, and because this is a deduplication key the "
			+ "collision never surfaces as an error -- the second message reads as already seen and is "
			+ "dropped, on the success path, where nothing prompts an investigation.");
	}

	/// <summary>
	/// SAFETY: the same straddling case across the second separator.
	/// </summary>
	[Fact]
	public void NotCollideWhenTheHandlerTermStraddlesTheSeparator()
	{
		var first = InboxDocumentKey.Compose("tenant", "msg", "A_B");
		var second = InboxDocumentKey.Compose("tenant", "msg_A", "B");

		first.ShouldNotBe(
			second,
			"ambiguity at the second separator drops messages exactly as it does at the first. Both "
			+ "boundaries have to be unambiguous, not just the one someone happened to test.");
	}

	/// <summary>
	/// LIVENESS: the same triple always renders the same key.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arms above are satisfied by a composition that returns something
	/// different every call -- a fresh GUID would pass all of them -- and deduplication would never
	/// recognise a redelivery. That is the opposite failure and the more damaging one: every message
	/// processed twice, forever, with nothing reporting it.
	/// </remarks>
	[Fact]
	public void RenderTheSameKeyForTheSameTriple() =>
		InboxDocumentKey.Compose("tenant", "message", "Handler").ShouldBe(
			InboxDocumentKey.Compose("tenant", "message", "Handler"),
			"deduplication depends on a redelivery rendering the SAME key. A composition that varied per "
			+ "call would satisfy every collision arm above and recognise no duplicate ever.");

	/// <summary>
	/// LIVENESS: distinct handlers for one message are distinct keys.
	/// </summary>
	/// <remarks>
	/// D1 is scoped per handler type: two handlers must each process the same message once. Collapsing
	/// them would let the first handler's completion suppress the second's, which is a dropped message
	/// rather than a duplicate.
	/// </remarks>
	[Fact]
	public void SeparateTwoHandlersOfTheSameMessage() =>
		InboxDocumentKey.Compose("tenant", "message", "HandlerA").ShouldNotBe(
			InboxDocumentKey.Compose("tenant", "message", "HandlerB"),
			"D1 is scoped per handler type: two handlers each process the message once. Collapsing them "
			+ "would let the first handler's completion suppress the second's -- a dropped message.");

	/// <summary>
	/// LIVENESS: distinct tenants for one message and handler are distinct keys.
	/// </summary>
	[Fact]
	public void SeparateTwoTenantsOfTheSameMessageAndHandler() =>
		InboxDocumentKey.Compose("tenantA", "message", "Handler").ShouldNotBe(
			InboxDocumentKey.Compose("tenantB", "message", "Handler"),
			"two tenants' messages are different messages. Collapsing them would let one tenant's "
			+ "processing suppress another's, which is a cross-tenant dropped message.");

	/// <summary>
	/// A blank term is refused rather than rendered, because a blank cannot be told from an absent one.
	/// </summary>
	[Fact]
	public void RefuseABlankTerm()
	{
		_ = Should.Throw<ArgumentException>(() => InboxDocumentKey.Compose(" ", "message", "Handler"));
		_ = Should.Throw<ArgumentException>(() => InboxDocumentKey.Compose("tenant", " ", "Handler"));
		_ = Should.Throw<ArgumentException>(() => InboxDocumentKey.Compose("tenant", "message", " "));
	}
}
