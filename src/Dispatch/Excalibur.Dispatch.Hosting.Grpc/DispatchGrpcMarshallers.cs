// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Grpc.Core;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Creates gRPC marshallers for Dispatch messages from source-generated metadata.
/// </summary>
/// <remarks>
/// A marshaller is the only thing a gRPC method needs to know about its message type, so any
/// <see cref="Marshaller{T}"/> works with <see cref="DispatchGrpcServiceBuilder"/>: one built from a
/// protobuf-generated type's parser keeps the protobuf wire format, and the helper here gives a JSON
/// payload whose serializer is generated at compile time, which is what keeps the method free of
/// reflection under trimming and Native AOT.
/// </remarks>
public static class DispatchGrpcMarshallers
{
	/// <summary>
	/// Creates a marshaller that writes and reads <typeparamref name="T"/> as UTF-8 JSON through the supplied metadata.
	/// </summary>
	/// <typeparam name="T">The message type.</typeparam>
	/// <param name="typeInfo">Source-generated metadata for <typeparamref name="T"/>, from a <c>JsonSerializerContext</c>.</param>
	/// <returns>A marshaller that refuses a payload that deserializes to <see langword="null"/>.</returns>
	public static Marshaller<T> Json<T>(JsonTypeInfo<T> typeInfo)
		where T : class
	{
		ArgumentNullException.ThrowIfNull(typeInfo);

		return Marshallers.Create(
			value => JsonSerializer.SerializeToUtf8Bytes(value, typeInfo),
			bytes => JsonSerializer.Deserialize(bytes, typeInfo)
				?? throw new InvalidDataException("The gRPC payload deserialized to null; a Dispatch message is required."));
	}
}
