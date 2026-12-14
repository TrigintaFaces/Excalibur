// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Tests.CloudEvents;

/// <summary>
/// The options CloudEvents serialization runs through resolve the envelope's own types without falling
/// back to reflection.
/// </summary>
/// <remarks>
/// <para>
/// This used to be asserted at RUNTIME, and in the wrong package: the core messaging serializer composed
/// the CloudEvents source-generated context into its default resolver chain and then called
/// <c>GetTypeInfo(typeof(CloudEvent))</c> to prove the metadata was there. That made the SDK
/// non-trimmable for every consumer of the core package, because a source-generated context roots every
/// type it covers — a consumer using the framework only as an in-process mediator paid the deployed size
/// and the first-use metadata build for an encoding they never touch.
/// </para>
/// <para>
/// The runtime probe is retired rather than relocated, and the reason is measured rather than stylistic.
/// <c>CloudEventJsonContext.Default</c> is a process-wide singleton whose type-info cache is shared, so
/// resolving the envelope types reaches <see cref="object"/> and caches a <c>JsonTypeInfo</c> bound to
/// that context's own options. A caller then observes their payload metadata attached to a different
/// options instance than the one they hold — which
/// <c>CloudEventMetadataFormatterConformanceShould</c> asserts against directly, and which no copy of
/// the options avoids, because the cache lives on the shared context and not on the options.
/// </para>
/// <para>
/// So the guarantee moves from a runtime assertion to this build-time one. It is the same claim —
/// envelope metadata is PRESENT, not that a CloudEvent's whole nested graph is serializable, and not
/// anything about a consumer's own payload types — made where it costs a consumer nothing at startup.
/// A regression now fails here instead of at a consumer's first publish.
/// </para>
/// </remarks>
public sealed class CloudEventEnvelopeMetadataIsPresentShould
{
    /// <summary>
    /// A payload resolver that covers nothing, so any metadata these arms find came from the framework's
    /// own envelope context rather than from the payload side.
    /// </summary>
    private static readonly IJsonTypeInfoResolver EmptyPayloadResolver = JsonTypeInfoResolver.Combine();

    [Theory]
    [InlineData(typeof(CloudEvent))]
    [InlineData(typeof(Uri))]
    [InlineData(typeof(Dictionary<string, object>))]
    public void ResolveTheEnvelopeTypesOnTheSourceGeneratedPath(Type envelopeType)
    {
        var options = CloudEventPayloadSerialization.CreateOptions(EmptyPayloadResolver);

        // TryGetTypeInfo, not GetTypeInfo: the predicate is "the chain covers this type", and
        // GetTypeInfo answers it by THROWING, which an arm can only observe as an exception type.
        options.TryGetTypeInfo(envelopeType, out var typeInfo).ShouldBeTrue(
            $"{envelopeType.Name} must resolve from the framework's own CloudEvents metadata. A consumer "
            + "whose resolver covers only their payloads still has to be able to encode the envelope, and "
            + "on a trimmed or ahead-of-time host there is no reflection fallback to rescue the call.");
        typeInfo.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(typeof(CloudEvent))]
    [InlineData(typeof(Uri))]
    [InlineData(typeof(Dictionary<string, object>))]
    public void ResolveTheEnvelopeTypesOnTheReflectionPath(Type envelopeType)
    {
#pragma warning disable IL2026, IL3050 // Exercising the annotated path is the point of this arm.
        var options = CloudEventPayloadSerialization.CreateReflectionOptions();
#pragma warning restore IL2026, IL3050

        options.TryGetTypeInfo(envelopeType, out var typeInfo).ShouldBeTrue(
            $"{envelopeType.Name} must resolve on the reflection path too. The framework's envelope "
            + "context is composed FIRST on both paths, so only the payload falls through to reflection.");
        typeInfo.ShouldNotBeNull();
    }

    [Fact]
    public void ResolveTheEnvelopeFromTheFrameworkContextRatherThanThePayloadResolver()
    {
        // Positive control for the two theories above: without the framework's context, these same
        // assertions fail. An arm that passed because SOMETHING in the chain happened to cover
        // CloudEvent would be indistinguishable from one passing for the right reason.
        var withoutFrameworkContext = new JsonSerializerOptions { TypeInfoResolver = EmptyPayloadResolver };
        withoutFrameworkContext.MakeReadOnly();

        withoutFrameworkContext.TryGetTypeInfo(typeof(CloudEvent), out _).ShouldBeFalse(
            "POSITIVE CONTROL FAILED: an empty resolver chain already resolves CloudEvent, so the arms "
            + "above cannot tell the framework's envelope metadata from an accident.");
    }
}
