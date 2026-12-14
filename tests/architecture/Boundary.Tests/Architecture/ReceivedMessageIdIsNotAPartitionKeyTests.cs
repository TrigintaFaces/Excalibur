// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

namespace Boundary.Tests.Architecture;

/// <summary>
/// Forbids a transport from assigning a NON-INJECTIVE value to a transport message's identifier.
/// </summary>
/// <remarks>
/// <para>
/// THE REQUIREMENT. <c>TransportMessage.Id</c>, <c>TransportReceivedMessage.DeliveryId</c> and
/// <c>TransportReceivedMessage.MessageId</c> all promise that two DISTINCT messages never carry the same
/// value. A Kafka partition key breaks that by construction: it is the entity id by convention, so every
/// message for one order, customer or account carries the same key.
/// </para>
/// <para>
/// THE MEMBER NAMES ARE PART OF THE DETECTOR, which is why the pattern names three of them. The received
/// message's identifier was once called <c>Id</c>; it is now <c>DeliveryId</c>, and a pattern anchored on
/// <c>\bId</c> cannot match <c>DeliveryId</c> — there is no word boundary inside the name. So the rename
/// alone would have left this arm GREEN and blind to the entire received-message surface, which is the
/// failure mode it exists to catch in others. <c>MessageId</c> is covered too, and it is the most
/// expensive of the three: it is documented as the key an inbox deduplicates on, so a non-injective value
/// there does not merely mislabel a message, it suppresses a distinct one.
/// </para>
/// <para>
/// WHY IT IS A SOURCE ASSERTION rather than a behavioural one, stated so nobody reads it as more than it
/// is. The mappings live in <c>private</c> methods and exercising them for real needs a broker that
/// redelivers, so the alternatives were widening production visibility for a test — which the project's
/// internal-first rule forbids — or asserting the structure. Here the structure IS the requirement: the
/// defect was a non-injective expression being REACHABLE, so forbidding the expression forbids the
/// defect. The limit: this does not prove a provider's chosen fallback is injective, only that the one
/// known non-injective value is not used as an identifier.
/// </para>
/// <para>
/// WHY IT EXISTS. Three sites shipped it. Two Kafka receive paths had
/// <c>Id = messageId ?? consumeResult.Message.Key ?? &lt;injective&gt;</c> — a non-injective rung
/// PREFERRED over an injective one, reached whenever the producer set no message-id header, which is
/// every producer outside this framework. The third, in the dead-letter consumer, had no fallback at all:
/// <c>Id = result.Message.Key</c>, with the very next line recording that same value under the property
/// name <c>PartitionKey</c> — the code named it correctly one line below using it as an identifier.
/// Nothing deduplicated on these values, so no consumer lost a message; what made it worth closing is
/// that the properties are documented as identifiers, so the next person sourcing a deduplication key
/// from the wire would have taken them at their word.
/// </para>
/// <para>
/// THE THIRD SITE WAS FOUND BY THIS ARM, not by the grep that preceded it — that grep required the key to
/// be followed by <c>??</c> and the third site has no fallback.
/// </para>
/// </remarks>
[Trait("Category", "Architecture")]
public sealed class ReceivedMessageIdIsNotAPartitionKeyTests
{
	// The gap must not cross a COMMA. An object initializer is ONE statement, so a gap bounded only on
	// ';' runs from the Id member into Properties and flags the one place a partition key BELONGS. That
	// false positive is pinned as a liveness case below, because the first version of this detector
	// produced it and a check that forbids correct code gets deleted rather than obeyed.
	private const string Pattern = @"\b(?:Delivery|Message)?Id\s*=\s*[^;,]{0,200}?\bMessage\.Key\b";

	private static readonly string RepoRoot = TestHelpers.GetRepositoryRoot();

	[Fact]
	public void NoTransportAssignsAPartitionKeyToAMessageIdentifier()
	{
		var transportRoot = Path.Combine(RepoRoot, "src", "Dispatch");
		Directory.Exists(transportRoot).ShouldBeTrue(
			$"the source root '{transportRoot}' must exist, or this arm scans nothing and passes "
			+ "vacuously — which is the failure mode it is written to catch in others.");

		var sources = Directory.GetFiles(transportRoot, "*.cs", SearchOption.AllDirectories);

		sources.Length.ShouldBeGreaterThan(
			100,
			"this arm must actually have files to read. A scan over an empty or mis-rooted directory "
			+ "reports the same clean result as a compliant tree.");

		var regex = new Regex(Pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(5));
		var offending = new List<string>();

		foreach (var file in sources)
		{
			var text = File.ReadAllText(file);
			if (!text.Contains("Message.Key", StringComparison.Ordinal))
			{
				continue;
			}

			foreach (var match in regex.Matches(text).Cast<Match>())
			{
				var line = text.Take(match.Index).Count(c => c == '\n') + 1;
				offending.Add($"{Path.GetRelativePath(RepoRoot, file)}:{line}");
			}
		}

		offending.ShouldBeEmpty(
			"a transport assigned a partition key to a message identifier. A partition key is the ENTITY "
			+ "id by convention, so it is shared by every message for that entity — two distinct messages "
			+ "then carry the same identifier, which is exactly what those properties promise cannot "
			+ "happen. Use the producer's own identifier where the wire carries one, and otherwise a value "
			+ "distinct per broker record: an append position, a receipt, a delivery tag. Record the "
			+ "partition key under its own property name instead. Offending sites: "
			+ string.Join(", ", offending));
	}

	[Fact]
	public void TheDetectorMatchesWhatItForbidsAndSparesWhatItMustNot()
	{
		// LIVENESS. The arm above asserts an ABSENCE, and an absence produced by a pattern that cannot
		// match is indistinguishable from a compliant tree. These pin the pattern against the exact
		// expressions that shipped AND against the correct code it must not forbid.
		var regex = new Regex(Pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(5));

		var shippedWithFallback = "\t\t\tId = messageId ?? consumeResult.Message.Key ?? receiptHandle,";
		var shippedWithoutFallback = "\t\t\tId = result.Message.Key,";
		var wrapped = "\t\t\tId = messageId\n\t\t\t\t?? consumeResult.Message.Key\n\t\t\t\t?? receiptHandle,";

		regex.IsMatch(shippedWithFallback).ShouldBeTrue(
			"must match the single-line expression that shipped in both Kafka receive paths, or the arm "
			+ "above proves nothing about the defect it was written for.");

		regex.IsMatch(shippedWithoutFallback).ShouldBeTrue(
			"must match the dead-letter consumer's shape, which had NO fallback. A pattern requiring a "
			+ "'??' after the key missed this site entirely — that is how it survived the first sweep.");

		regex.IsMatch(wrapped).ShouldBeTrue(
			"must match a WRAPPED assignment. A line-based pattern would miss it, and a reformat is "
			+ "exactly how the forbidden shape would return unnoticed.");

		// THE RENAME ARM. The received message's identifier is now DeliveryId, and the sibling
		// deduplication key is MessageId. A pattern anchored on `\bId` matches neither -- there is no word
		// boundary inside either name -- so without these two the rename would have turned the arm above
		// into a scan that cannot fail over the whole received-message surface, reporting clean.
		var renamedDeliveryId = "\t\t\tDeliveryId = messageId ?? consumeResult.Message.Key ?? receiptHandle,";
		regex.IsMatch(renamedDeliveryId).ShouldBeTrue(
			"must match the forbidden shape under the member's CURRENT name. Mutate the pattern's "
			+ "'(?:Delivery|Message)?' group away and this arm goes red while the scan above stays green, "
			+ "which is the whole reason this case is here.");

		var dedupKey = "\t\t\tMessageId = consumeResult.Message.Key,";
		regex.IsMatch(dedupKey).ShouldBeTrue(
			"must match a partition key assigned to the DEDUPLICATION key. This is the most expensive "
			+ "placement of the three: a non-injective value here makes an inbox suppress a message it "
			+ "has never seen, and nothing downstream ever learns.");

		var compliant = "\t\t\tId = messageId ?? receiptHandle,";
		regex.IsMatch(compliant).ShouldBeFalse(
			"must NOT match the compliant form, or it would forbid the fix itself.");

		var compliantRenamed = "\t\t\tDeliveryId = messageId ?? receiptHandle,";
		regex.IsMatch(compliantRenamed).ShouldBeFalse(
			"must NOT match the compliant form under the current name either.");

		// The false positive the first version of this detector actually produced.
		var legitimatePartitionKeyUse =
			"\t\t\tId = $\"{result.Topic}:{result.Partition.Value}\",\n"
			+ "\t\t\tBody = result.Message.Value,\n"
			+ "\t\t\tProperties = { [PropertyKeys.PartitionKey] = result.Message.Key, },";

		regex.IsMatch(legitimatePartitionKeyUse).ShouldBeFalse(
			"must NOT reach across an object initializer into Properties. Recording a partition key "
			+ "under its own property name is CORRECT and is the only place it belongs; the first "
			+ "version of this detector flagged exactly that — a structural check forbidding the right "
			+ "code while the defect it was written for was already fixed.");
	}
}
