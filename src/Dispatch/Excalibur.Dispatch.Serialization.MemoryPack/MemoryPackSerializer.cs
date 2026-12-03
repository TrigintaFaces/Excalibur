// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Buffers;
using System.Diagnostics.CodeAnalysis;

using Mp = global::MemoryPack.MemoryPackSerializer;

namespace Excalibur.Dispatch.Serialization.MemoryPack;

/// <summary>
/// Consolidated MemoryPack serializer implementing <see cref="ISerializer"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is an opt-in binary serializer; System.Text.Json is the default.
/// It consolidates the previously separate MemoryPackPluggableSerializer and
/// MemoryPackInternalSerializer into a single class.
/// </para>
/// <para>
/// <b>Serializer ID:</b> <see cref="SerializerIds.MemoryPack"/> (1)
/// </para>
/// </remarks>
public sealed class MemoryPackSerializer : ISerializer
{
	/// <inheritdoc />
	public string Name => "MemoryPack";

	/// <inheritdoc />
	public string Version => typeof(global::MemoryPack.MemoryPackSerializer).Assembly
		.GetName().Version?.ToString() ?? "Unknown";

	/// <inheritdoc />
	public string ContentType => "application/x-memorypack";

	/// <inheritdoc />
	public void Serialize<T>(T value, IBufferWriter<byte> bufferWriter)
	{
		ArgumentNullException.ThrowIfNull(value);
		ArgumentNullException.ThrowIfNull(bufferWriter);

		try
		{
			Mp.Serialize(bufferWriter, value);
		}
		catch (SerializationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw SerializationException.Wrap<T>("serialize", ex);
		}
	}

	/// <inheritdoc cref="ISerializer.Deserialize{T}"/>
	[SuppressMessage("Usage", "CA2263:Prefer generic overload when type is known",
		Justification = "The generic overload requires DynamicallyAccessedMembers.All on T, which the interface method cannot declare; the type-keyed overload resolves the same registered formatter.")]
	public T Deserialize<T>(ReadOnlySpan<byte> data)
	{
		try
		{
			// The type-keyed overload resolves the source-generated formatter registered for T. The generic
			// overload demands DynamicallyAccessedMembers.All on T, which this interface method cannot declare.
			return (T)(Mp.Deserialize(typeof(T), data)
				?? throw SerializationException.NullResult<T>());
		}
		catch (SerializationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw SerializationException.Wrap<T>("deserialize", ex);
		}
	}

	/// <inheritdoc />
	public byte[] SerializeObject(object value, Type type)
	{
		ArgumentNullException.ThrowIfNull(value);
		ArgumentNullException.ThrowIfNull(type);

		try
		{
			return Mp.Serialize(type, value);
		}
		catch (Exception ex) when (ex is not ArgumentNullException)
		{
			throw SerializationException.WrapObject(type, "serialize", ex);
		}
	}

	/// <inheritdoc />
	public object DeserializeObject(ReadOnlySpan<byte> data, Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		try
		{
			return Mp.Deserialize(type, data)
				?? throw SerializationException.NullResultForType(type);
		}
		catch (SerializationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw SerializationException.WrapObject(type, "deserialize", ex);
		}
	}

}
