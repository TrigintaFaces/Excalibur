// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The CloudEvents protocol binding a transport speaks, which decides how binary-mode attributes are
/// named on the wire.
/// </summary>
/// <remarks>
/// <para>
/// <b>Binary mode is exactly the thing a protocol binding defines, so a transport with no binding has no
/// <i>conformant</i> binary mode — and that is a limit on what we may CLAIM, not on what we may read.</b>
/// Structured mode is defined by the core specification rather than by any binding — the whole event as
/// JSON under <c>application/cloudevents+json</c> — so it is conformant anywhere bytes and a content type
/// travel together, and <see cref="StructuredOnly"/> is the honest answer where nothing binary is written
/// or received.
/// </para>
/// <para>
/// <b>Where this framework already writes attribute names on an unbound transport, it must also read
/// them.</b> That is <see cref="HouseConvention"/>, and it is not an invented prefix filling a gap: the
/// spelling is already on the wire, and refusing to recognise it would publish events this library
/// cannot itself consume. <b>What must never happen is calling such a spelling a protocol binding</b> —
/// a private convention described as spec compliance is the failure the distinction exists to prevent.
/// The convention is legitimate; the claim about it is what has to stay honest.
/// </para>
/// <para>
/// <b>The binding is supplied by the transport rather than looked up.</b> A lookup keyed by transport is
/// a second place to forget one; a required argument cannot be forgotten, because the registration does
/// not compile without it.
/// </para>
/// </remarks>
public sealed class CloudEventBinding
{
	private CloudEventBinding(string name, CloudEventAttributeMatch match, params string[] attributePrefixes)
	{
		Name = name;
		Match = match;
		AttributePrefixes = attributePrefixes;
	}

	/// <summary>
	/// Gets the AMQP 1.0 binding, used by transports whose wire protocol is AMQP 1.0.
	/// </summary>
	/// <remarks>
	/// Reads three spellings and they are <b>not</b> the same kind of thing:
	/// <list type="bullet">
	/// <item>
	/// <c>cloudEvents_</c> — what this framework writes, and what the binding's current revision prefers.
	/// The underscore is preferred for a concrete reason: a colon is not permitted in a JMS 2.0 property
	/// identifier, so the colon form cannot be used in a JMS message selector, and AMQP-to-JMS bridging
	/// is ordinary on these transports.
	/// </item>
	/// <item>
	/// <c>cloudEvents:</c> — the <b>only</b> spelling the released revision of the binding permitted.
	/// A publisher conformant to it writes the colon exclusively and stays conformant forever, so this
	/// read is <b>permanent</b>. It is compatibility with the standard, not with our own history, and it
	/// must never be scheduled for removal.
	/// </item>
	/// <item>
	/// <c>ce-</c> — the HTTP binding's prefix, read so that messages written over AMQP with that spelling
	/// by earlier releases of this framework still decode. It is the only member of this set that may
	/// eventually be withdrawn.
	/// </item>
	/// </list>
	/// </remarks>
	public static CloudEventBinding Amqp10 { get; } = new("AMQP 1.0", CloudEventAttributeMatch.Prefixed, "cloudEvents_", "cloudEvents:", "ce-");

	/// <summary>
	/// Gets the Kafka binding, which assigns <c>ce_</c> because a Kafka header key cannot carry a hyphen.
	/// </summary>
	public static CloudEventBinding Kafka { get; } = new("Kafka", CloudEventAttributeMatch.Prefixed, "ce_");

	/// <summary>
	/// Gets the IBM MQ spelling, which assigns <c>ce_</c> because an IBM MQ property name cannot carry a
	/// hyphen.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Like <see cref="HouseConvention"/> this is a house spelling and not a protocol binding</b> — the
	/// specification assigns IBM MQ none, and calling a private convention a binding is the claim this type
	/// exists to keep honest. It is separate from <see cref="HouseConvention"/> for a platform reason rather
	/// than a stylistic one: IBM MQ validates a property name as a Java identifier, so the hyphenated
	/// spelling is not merely unconventional there but <b>unsettable</b> — the queue manager refuses it with
	/// <c>MQRC_PROPERTY_NAME_ERROR</c> (2442).
	/// </para>
	/// <para>
	/// No hyphenated spelling is read on IBM MQ, because no message can carry one.
	/// </para>
	/// <para>
	/// It shares <see cref="Kafka"/>'s underscore for the same class of reason and is declared separately
	/// anyway: two transports whose prefixes agree by coincidence of platform rules are one edit away from
	/// disagreeing, and a shared constant would make that edit silent.
	/// </para>
	/// </remarks>
	public static CloudEventBinding IbmMq { get; } = new("IBM MQ (ce_)", CloudEventAttributeMatch.Prefixed, "ce_");

	/// <summary>
	/// Gets the MQTT binding, which assigns bare attribute names carried as user properties.
	/// </summary>
	/// <remarks>
	/// Bare names are honoured <b>only</b> here. Probing them on a transport whose binding does not assign
	/// them is how an ordinary application property called <c>id</c> or <c>type</c> becomes a CloudEvents
	/// attribute by accident.
	/// </remarks>
	public static CloudEventBinding Mqtt { get; } = new("MQTT", CloudEventAttributeMatch.Bare);

	/// <summary>
	/// Gets the Google Cloud Pub/Sub binding, which assigns <c>ce-</c>-prefixed message attributes.
	/// </summary>
	/// <remarks>
	/// Defined by Google's <i>Google Cloud Pub/Sub Protocol Binding for CloudEvents</i>, version 1.0, published
	/// as a working draft at <c>https://github.com/googleapis/google-cloudevents/blob/main/docs/spec/pubsub.md</c>.
	/// In binary mode each context attribute is a message attribute named <c>ce-</c> plus the attribute
	/// name, and the message's <c>content-type</c> attribute is the event's <c>datacontenttype</c>. A
	/// <c>content-type</c> beginning with <c>application/cloudevents</c> selects structured mode.
	/// </remarks>
	public static CloudEventBinding GooglePubSub { get; } = new("Google Cloud Pub/Sub", CloudEventAttributeMatch.Prefixed, "ce-");

	/// <summary>
	/// Gets the <c>ce-</c> spelling this framework uses on transports the CloudEvents specification
	/// assigns no protocol binding to.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>A documented house convention, not a protocol binding, and it must not be described as one.</b>
	/// It applies where no protocol binding exists — AMQP 0-9-1 and SQS/SNS — and the spelling is borrowed
	/// from the HTTP binding because that is what this framework has always written there. Pub/Sub has its
	/// own binding, <see cref="GooglePubSub"/>, which assigns the same spelling.
	/// </para>
	/// <para>
	/// It applies only where the platform can carry a hyphen in a property name; IBM MQ cannot, and uses
	/// <see cref="IbmMq"/>.
	/// </para>
	/// <para>
	/// <b>A binding answers two independent questions.</b>
	/// <list type="number">
	/// <item>
	/// <b>What do we EMIT?</b> A transport whose adapter writes these names and whose receiver refuses
	/// to read them publishes events it cannot itself consume. The format is on the wire either way, so
	/// declining to read it buys no conformance and costs the round trip.
	/// </item>
	/// <item>
	/// <b>What can we BE SENT?</b> Independent of the first: a transport that emits nothing may still
	/// receive these names from a third-party publisher.
	/// </item>
	/// </list>
	/// <b>Either answer alone justifies this binding.</b> Assign <see cref="StructuredOnly"/> only when
	/// <i>both</i> are no — nothing emits binary attributes and nothing can arrive carrying them.
	/// </para>
	/// </remarks>
	public static CloudEventBinding HouseConvention { get; } = new("house convention (ce-)", CloudEventAttributeMatch.Prefixed, "ce-");

	/// <summary>
	/// Gets the binding for a transport the specification assigns none to, which therefore offers
	/// structured mode only.
	/// </summary>
	/// <remarks>
	/// Carries no attribute prefixes, so no inbound message is read as a binary-mode CloudEvent. Structured
	/// mode is unaffected: it is recognised by content type and needs no binding at all, so these
	/// transports send and receive CloudEvents conformantly — just not in binary mode, which for them does
	/// not exist to be conformant with.
	/// </remarks>
	public static CloudEventBinding StructuredOnly { get; } = new("structured only", CloudEventAttributeMatch.None);

	/// <summary>Gets the binding's name, for diagnostics.</summary>
	internal string Name { get; }

	/// <summary>
	/// Gets how this binding names binary-mode attributes on the wire.
	/// </summary>
	/// <remarks>
	/// <b>Stated as a mode rather than inferred from an empty prefix.</b> "Bare names" and "no binary
	/// mode at all" are different facts about a transport, and expressing the first as a prefix that
	/// happens to be the empty string made them a one-element-versus-zero-element distinction that
	/// nothing named. A reader could not tell which was intended, and neither could a reviewer.
	/// </remarks>
	internal CloudEventAttributeMatch Match { get; }

	/// <summary>
	/// Gets the attribute-name prefixes this binding recognises inbound, most-preferred first.
	/// </summary>
	/// <remarks>
	/// Empty unless <see cref="Match"/> is <see cref="CloudEventAttributeMatch.Prefixed"/>.
	/// </remarks>
	internal IReadOnlyList<string> AttributePrefixes { get; }
}
