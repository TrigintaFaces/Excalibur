// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Boundary.Tests.Architecture;

/// <summary>
/// Requires every transport receiver and subscriber that builds a received message to make a DECISION
/// about the message's identity, rather than leaving it unset.
/// </summary>
/// <remarks>
/// <para>
/// THE REQUIREMENT. <c>TransportReceivedMessage.MessageId</c> is the key an inbox deduplicates on, and its
/// contract says a <see langword="null"/> value MEANS the message has no identity that survives
/// redelivery — so no deduplication can apply to it. That makes the property's default dangerous in a way
/// most defaults are not: a provider that simply never assigns it does not omit a value, it STATES A
/// FALSEHOOD to the inbox. A consumer who enables deduplication and moves a handler onto that transport
/// gets at-least-once with no duplicate suppression, and nothing in the output distinguishes that from
/// working deduplication.
/// </para>
/// <para>
/// WHY IT EXISTS. Three sites shipped it. <c>GrpcTransportReceiver</c> and <c>GrpcTransportSubscriber</c>
/// read the producer's own id off the wire into the delivery identifier and never assigned
/// <c>MessageId</c>; <c>IbmMqTransportReceiver</c> did the same with the MQMD MsgId, which survives a
/// backout and redelivery. In all three the stable identity was not merely available — it was the very
/// field being read.
/// </para>
/// <para>
/// WHY IT IS A SOURCE ASSERTION, stated so nobody reads it as more than it is. The mappings are
/// <c>private</c> and exercising them for real needs a broker per provider, so the alternatives were
/// widening production visibility for a test — which the project's internal-first rule forbids — or
/// asserting the structure. The limit: this proves a provider DECIDED, not that it decided CORRECTLY. A
/// provider assigning <c>MessageId = null</c> explicitly passes, and that is deliberate — for a transport
/// whose wire genuinely carries no durable identity, null is the honest answer and the contract says so.
/// What this forbids is reaching that value by never considering the question.
/// </para>
/// <para>
/// SCOPE. Only receivers and subscribers in the shipped transport packages, because only they ORIGINATE a
/// received message from a broker record. A test-data builder, a conformance fixture, the in-memory
/// testing provider and the CloudEvent decoding decorator all construct or copy the type without being the
/// authority on its identity, and are correctly outside this rule.
/// </para>
/// </remarks>
[Trait("Category", "Architecture")]
public sealed class EveryReceiverReportsAMessageIdentityTests
{
	private static readonly string RepoRoot = TestHelpers.GetRepositoryRoot();

	/// <summary>
	/// The predicate, factored out so it can be driven both ways by
	/// <see cref="TheDetectorMatchesWhatItForbidsAndSparesWhatItMustNot"/>. A file-scan arm that only ever
	/// sees a compliant tree cannot demonstrate it is able to fail.
	/// </summary>
	/// <param name="source"> The file's text. </param>
	/// <returns>
	/// <see langword="true"/> when the file originates a received message without deciding its identity.
	/// </returns>
	internal static bool OmitsTheMessageIdentity(string source) =>
		source.Contains("new TransportReceivedMessage", StringComparison.Ordinal)
		&& !source.Contains("MessageId =", StringComparison.Ordinal);

	/// <summary>
	/// Matches a message identity populated from a DELIVERY value, which the contract forbids outright.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The omission predicate above is satisfied by the WRONG FIX: a contributor who sees a null
	/// <c>MessageId</c> beside a populated <c>DeliveryId</c> wires the two together, believes a gap is
	/// closed, and passes a check that only asked whether a decision was made. This is the arm that
	/// forecloses it — the contract's prohibition made executable.
	/// </para>
	/// <para>
	/// It keys on <c>DeliveryId</c> and nothing else, deliberately. A sweep keyed on an identifier's NAME
	/// would flag sound code: Pulsar assigns <c>MessageId = messageId ?? receiptHandle</c>, and its receipt
	/// handle is the broker's own entry id, which names the same entry on every redelivery. The same local
	/// name means the opposite thing one package over, where an SQS receipt handle is delivery-scoped. So
	/// stability is a property of the broker, never of the variable's name — but <c>DeliveryId</c> is
	/// per-delivery BY CONTRACT, so reading a message identity out of it is unambiguous.
	/// </para>
	/// <para>
	/// The character class stops at a comma so the pattern cannot run out of the <c>MessageId</c> member and
	/// into the <c>DeliveryId</c> member beside it, which is the one place a delivery value belongs.
	/// </para>
	/// <para>
	/// <b>IT IS APPLIED ONLY INSIDE A CONSTRUCTION SITE, and that bound is load-bearing rather than tidy.</b>
	/// <c>MessageId</c> is also the name of a field on the settlement RPC request types, where assigning it
	/// from the delivery identifier is CORRECT — you settle a delivery, not a message. Measured: the
	/// file-wide form of this pattern flagged <c>GrpcTransportReceiver</c> twice for
	/// <c>GrpcAcknowledgeRequest.MessageId = message.DeliveryId</c>, which is exactly the sound code the
	/// prohibition must not forbid. Keying on a member NAME across a whole file is the same mistake as
	/// keying on a variable name, one scope wider.
	/// </para>
	/// </remarks>
	internal const string FabricationPattern = @"\bMessageId\s*=\s*[^;,]{0,200}?\b[Dd]eliveryId\b";

	/// <summary>
	/// Whether the file populates a RECEIVED MESSAGE's identity from a delivery value.
	/// </summary>
	/// <remarks>
	/// Scans only the object-initializer windows that construct a <c>TransportReceivedMessage</c>: from each
	/// <c>new TransportReceivedMessage</c> to the <c>};</c> that closes the statement. A construction with no
	/// terminator in the remaining text is scanned to the end of the file, so a malformed or unusual site
	/// fails toward being CHECKED rather than skipped.
	/// </remarks>
	/// <param name="source"> The file's text. </param>
	/// <returns> <see langword="true"/> when the forbidden wiring is present at a construction site. </returns>
	internal static bool FabricatesTheMessageIdentity(string source)
	{
		const string Marker = "new TransportReceivedMessage";

		for (var at = source.IndexOf(Marker, StringComparison.Ordinal); at >= 0;
			at = source.IndexOf(Marker, at + Marker.Length, StringComparison.Ordinal))
		{
			var close = source.IndexOf("};", at, StringComparison.Ordinal);
			var window = close < 0 ? source[at..] : source[at..(close + 2)];

			if (System.Text.RegularExpressions.Regex.IsMatch(
					window,
					FabricationPattern,
					System.Text.RegularExpressions.RegexOptions.Singleline,
					TimeSpan.FromSeconds(5)))
			{
				return true;
			}
		}

		return false;
	}

	[Fact]
	public void EveryTransportReceiverAndSubscriberDecidesTheMessageIdentity()
	{
		var transportRoot = Path.Combine(RepoRoot, "src", "Dispatch");
		Directory.Exists(transportRoot).ShouldBeTrue(
			$"the source root '{transportRoot}' must exist, or this arm scans nothing and passes "
			+ "vacuously — which is the failure mode it is written to catch in others.");

		var originators = Directory
			.GetFiles(transportRoot, "*.cs", SearchOption.AllDirectories)
			.Where(static path =>
				Path.GetFileName(path).Contains("TransportReceiver", StringComparison.Ordinal)
				|| Path.GetFileName(path).Contains("TransportSubscriber", StringComparison.Ordinal))
			.Where(static path =>
				path.Contains(Path.Combine("Excalibur.Dispatch.Transport."), StringComparison.Ordinal))
			.Where(static path =>
				File.ReadAllText(path).Contains("new TransportReceivedMessage", StringComparison.Ordinal))
			.ToList();

		// CONTROL. A path typo, a package rename or a directory move would empty this list, and an empty
		// list reports the same clean result as a compliant tree. The real population is 14; the floor is
		// set below it so adding a provider does not fail the arm, and far enough above zero that a
		// mis-rooted scan cannot pass.
		originators.Count.ShouldBeGreaterThan(
			9,
			"this arm must actually have receivers to read. Found: "
			+ string.Join(", ", originators.Select(p => Path.GetRelativePath(RepoRoot, p))));

		// THE PROHIBITION. Checked over the same enumerated population, so the control above covers both:
		// a provider must not populate the message identity from a delivery value. Separate from the
		// omission list because the two have opposite remedies -- one needs a decision made, the other
		// needs a decision UNMADE.
		var fabricating = originators
			.Where(static path => FabricatesTheMessageIdentity(File.ReadAllText(path)))
			.Select(path => Path.GetRelativePath(RepoRoot, path))
			.ToList();

		fabricating.ShouldBeEmpty(
			"a transport receiver populated MessageId from a delivery value. MessageId is the key an inbox "
			+ "deduplicates on and DeliveryId is per-delivery BY CONTRACT, so wiring them together makes "
			+ "every redelivery present a new key: the inbox then deduplicates nothing while appearing to, "
			+ "and nothing downstream ever learns. If no producer identifier is available and the broker "
			+ "repeats nothing across redeliveries, leave MessageId NULL -- that is the honest answer and "
			+ "the receive path handles it by recording an unkeyed delivery on a counter. Offending sites: "
			+ string.Join(", ", fabricating));

		var offending = originators
			.Where(static path => OmitsTheMessageIdentity(File.ReadAllText(path)))
			.Select(path => Path.GetRelativePath(RepoRoot, path))
			.ToList();

		offending.ShouldBeEmpty(
			"a transport receiver builds a received message without deciding its MessageId. That property "
			+ "is the key an inbox deduplicates on, and leaving it unset does not report an absent identity "
			+ "— it reports that NO identity survives redelivery, which stops deduplication silently. "
			+ "Assign the producer's identifier where the wire carries one, otherwise a broker identifier "
			+ "that names the same record on every redelivery, otherwise null EXPLICITLY. Offending sites: "
			+ string.Join(", ", offending));
	}

	[Fact]
	public void TheDetectorMatchesWhatItForbidsAndSparesWhatItMustNot()
	{
		// LIVENESS. The arm above asserts an ABSENCE, and an absence produced by a predicate that cannot
		// match is indistinguishable from a compliant tree. These pin it against the exact shapes that
		// shipped AND against the correct code it must not forbid.

		var shipped = """
			return new TransportReceivedMessage
			{
				DeliveryId = grpcMessage.Id,
				Body = Convert.FromBase64String(grpcMessage.Body),
			};
			""";
		OmitsTheMessageIdentity(shipped).ShouldBeTrue(
			"must flag the shape that shipped in both gRPC receive paths and in IBM MQ: a received message "
			+ "built with a delivery identifier and no MessageId decision at all.");

		var fixedUp = """
			return new TransportReceivedMessage
			{
				DeliveryId = grpcMessage.Id,
				MessageId = string.IsNullOrEmpty(grpcMessage.Id) ? null : grpcMessage.Id,
			};
			""";
		OmitsTheMessageIdentity(fixedUp).ShouldBeFalse(
			"must NOT flag the fix, or it would forbid the correct code.");

		var honestlyNull = """
			return new TransportReceivedMessage
			{
				DeliveryId = deliveryTag,
				MessageId = null,
			};
			""";
		OmitsTheMessageIdentity(honestlyNull).ShouldBeFalse(
			"must NOT flag an EXPLICIT null. For a wire that carries no durable identity, null is the "
			+ "honest answer and the contract says so — what is forbidden is arriving there by never "
			+ "considering the question.");

		// THE WRONG FIX, which the omission predicate alone ADMITS. Without these cases the arm above says
		// only "a decision was made" and a provider that decided WRONGLY passes it.
		FabricatesTheMessageIdentity("""
			return new TransportReceivedMessage
			{
				DeliveryId = deliveryId,
				MessageId = deliveryId,
			};
			""").ShouldBeTrue("must flag a message identity read from a local delivery identifier.");

		FabricatesTheMessageIdentity("""
			var received = new TransportReceivedMessage
			{
				MessageId = message.DeliveryId,
			};
			""").ShouldBeTrue("must flag a message identity read from the delivery member.");

		FabricatesTheMessageIdentity("""
			return new TransportReceivedMessage
			{
				MessageId = producerId ?? received.DeliveryId,
			};
			""").ShouldBeTrue(
			"must flag a delivery value used as a FALLBACK, which is how this arrives in practice: the "
			+ "primary arm is correct and the fallback quietly makes the key per-delivery.");

		FabricatesTheMessageIdentity("""
			return new TransportReceivedMessage
			{
				MessageId = null,
				DeliveryId = deliveryTag,
			};
			""").ShouldBeFalse(
			"must NOT run out of the MessageId member and into the DeliveryId member beside it. Recording "
			+ "a delivery value under DeliveryId is CORRECT and is the only place it belongs; a pattern "
			+ "that forbade it would forbid every compliant receiver.");

		FabricatesTheMessageIdentity("""
			return new TransportReceivedMessage
			{
				MessageId = messageId ?? receiptHandle,
			};
			""").ShouldBeFalse(
			"must NOT flag Pulsar's sound form. Its receipt handle is the broker's own entry id, stable "
			+ "across redelivery; the identical local name is delivery-scoped one package over. Stability "
			+ "is a property of the broker, not of the variable's name, so this arm keys only on "
			+ "DeliveryId -- which is per-delivery by contract.");

		// THE MEASURED FALSE POSITIVE. The file-wide form of this pattern flagged GrpcTransportReceiver
		// twice for its settlement request, where the delivery identifier is the CORRECT value: you settle
		// a delivery, not a message. The construction-site bound is what spares it, and this arm is why
		// that bound cannot be removed as an optimisation.
		FabricatesTheMessageIdentity("""
			public async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken token)
			{
				var request = new GrpcAcknowledgeRequest
				{
					MessageId = message.DeliveryId,
					Action = "acknowledge",
				};
			}
			""").ShouldBeFalse(
			"must NOT flag a SETTLEMENT request's own MessageId field. Settling by the delivery identifier "
			+ "is correct, and keying on a member name across a whole file is the same mistake as keying on "
			+ "a variable name, one scope wider.");

		var notAnOriginator = """
			var key = message.MessageId ?? message.DeliveryId;
			""";
		FabricatesTheMessageIdentity(notAnOriginator).ShouldBeFalse(
			"must NOT flag a READ of the two members. The pump's attempt-counter key does exactly this and "
			+ "is not a message-identity assignment.");

		OmitsTheMessageIdentity(notAnOriginator).ShouldBeFalse(
			"must NOT flag a file that merely READS the identity. The rule is about originating a received "
			+ "message, and a predicate keyed on reads would flag the pump and every decorator.");
	}
}
