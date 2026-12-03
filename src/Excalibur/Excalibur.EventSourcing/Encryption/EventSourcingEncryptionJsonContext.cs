// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Compliance;

namespace Excalibur.EventSourcing.Encryption;

/// <summary>
/// Source-generated serializer metadata for the at-rest encryption envelope, so the event-store and
/// projection decrypt paths carry no reflection.
/// </summary>
/// <remarks>
/// <para>
/// This exists because the two decorators in this assembly used the reflection-based
/// <c>JsonSerializer.Deserialize&lt;EncryptedData&gt;</c> overload and carried AOT suppressions to justify
/// it, while the four equivalent paths in the compliance assembly already used a generated context. The
/// divergence was invisible at every call site: all six looked the same, and only two of them were
/// AOT-hostile.
/// </para>
/// <para>
/// <b>The at-rest DECRYPT path is the worst place in this framework to need reflection.</b> It runs on
/// every read of an encrypted field, and this framework exists to run trimmed and Native-AOT-published on
/// serverless and edge instances — so a reflective decrypt forfeits the capability a consumer chose it for,
/// on a path they cannot avoid.
/// </para>
/// <para>
/// It is deliberately a SECOND context rather than a move of the compliance one. That context is
/// <c>internal</c> to its own assembly and the envelope type it serializes lives in the abstractions
/// package; moving it would mean widening internals visibility between two shipped packages to save ten
/// lines, which is a worse trade than declaring the metadata where it is used.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(AllowDuplicateProperties = false)]
[JsonSerializable(typeof(EncryptedData))]
internal sealed partial class EventSourcingEncryptionJsonContext : JsonSerializerContext;
