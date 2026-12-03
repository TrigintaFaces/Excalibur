// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;

using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Excalibur.Dispatch.Serialization.Protobuf;

/// <summary>
/// Protocol Buffers implementation of <see cref="ISerializer"/>.
/// </summary>
/// <remarks>
/// <para>
/// Replaces ProtobufMessageSerializer. Opt-in serializer for Google Cloud Platform
/// and AWS interoperability.
/// </para>
/// <para>
/// <b>Serializer ID:</b> <see cref="SerializerIds.Protobuf"/> (4)
/// </para>
/// <para>
/// <b>Constraint:</b> Types must implement <see cref="IMessage"/>. Runtime checks
/// enforce this since <see cref="ISerializer"/> uses unconstrained generics.
/// </para>
/// </remarks>
public sealed class ProtobufSerializer : ISerializer
{
	private static readonly CompositeFormat TypeNotIMessageFormat =
		CompositeFormat.Parse("Type '{0}' does not implement IMessage. Protobuf serialization requires IMessage types.");

	private static readonly CompositeFormat NotRegisteredFormat =
		CompositeFormat.Parse("Protobuf message type '{0}' was not registered with this serializer.");
	private static readonly CompositeFormat NoParserFoundFormat =
		CompositeFormat.Parse("No static Parser property found on Protobuf type '{0}'.");

	internal const string ReflectionMessage =
		"Without registered message descriptors, ProtobufSerializer reads the static Parser and Descriptor properties "
		+ "of generated message types by reflection. Construct it with the message descriptors you serialize "
		+ "(for example OrderPlaced.Descriptor) for a trimmed or ahead-of-time published host.";

	private readonly ProtobufWireFormat _wireFormat;
	private readonly Func<Type, MessageDescriptor> _descriptorFor;
	private readonly Func<Type, MessageParser> _parserFor;

	/// <summary>
	/// Initializes a new instance with default options.
	/// </summary>
	[RequiresUnreferencedCode(ReflectionMessage)]
	[RequiresDynamicCode(ReflectionMessage)]
	public ProtobufSerializer()
		: this(new ProtobufSerializationOptions())
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ProtobufSerializer"/> class for the specified message
	/// types, resolving each parser from its descriptor rather than by reflection.
	/// </summary>
	/// <param name="messages">
	/// The descriptors of every message type this serializer handles, typically each generated type's static
	/// <c>Descriptor</c> property. A type not listed is refused.
	/// </param>
	/// <exception cref="ArgumentNullException"><paramref name="messages"/> is <see langword="null"/>.</exception>
	public ProtobufSerializer(params MessageDescriptor[] messages)
		: this(new ProtobufSerializationOptions(), messages)
	{
	}

	/// <summary>
	/// Initializes a new instance with the specified options.
	/// </summary>
	/// <param name="options">The Protobuf serialization options.</param>
	[RequiresUnreferencedCode(ReflectionMessage)]
	[RequiresDynamicCode(ReflectionMessage)]
	internal ProtobufSerializer(ProtobufSerializationOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		_wireFormat = options.WireFormat;
		_descriptorFor = GetDescriptor;
		_parserFor = GetParser;
	}

	internal ProtobufSerializer(ProtobufSerializationOptions options, IEnumerable<MessageDescriptor> messages)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(messages);
		_wireFormat = options.WireFormat;

		var registered = new Dictionary<Type, MessageDescriptor>();
		foreach (var descriptor in messages)
		{
			ArgumentNullException.ThrowIfNull(descriptor, nameof(messages));
			registered[descriptor.ClrType] = descriptor;
		}

		_descriptorFor = type => registered.TryGetValue(type, out var descriptor)
			? descriptor
			: throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, NotRegisteredFormat, type.FullName));
		_parserFor = type => _descriptorFor(type).Parser;
	}

	/// <inheritdoc />
	public string Name => "Protobuf";

	/// <inheritdoc />
	public string Version => typeof(IMessage).Assembly
		.GetName().Version?.ToString() ?? "Unknown";

	/// <inheritdoc />
	public string ContentType => _wireFormat == ProtobufWireFormat.Json
		? "application/json"
		: "application/x-protobuf";

	/// <inheritdoc />
	public void Serialize<T>(T value, IBufferWriter<byte> bufferWriter)
	{
		ArgumentNullException.ThrowIfNull(value);
		ArgumentNullException.ThrowIfNull(bufferWriter);

		if (value is not IMessage protoMessage)
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, TypeNotIMessageFormat, typeof(T).Name));
		}

		try
		{
			if (_wireFormat == ProtobufWireFormat.Json)
			{
				var json = JsonFormatter.Default.Format(protoMessage);
				var bytes = Encoding.UTF8.GetBytes(json);
				var span = bufferWriter.GetSpan(bytes.Length);
				bytes.CopyTo(span);
				bufferWriter.Advance(bytes.Length);
			}
			else
			{
				var bytes = protoMessage.ToByteArray();
				var span = bufferWriter.GetSpan(bytes.Length);
				bytes.CopyTo(span);
				bufferWriter.Advance(bytes.Length);
			}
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
	public T Deserialize<T>(ReadOnlySpan<byte> data)
	{
		if (!typeof(IMessage).IsAssignableFrom(typeof(T)))
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, TypeNotIMessageFormat, typeof(T).Name));
		}

		try
		{
			if (_wireFormat == ProtobufWireFormat.Json)
			{
				return (T)JsonParser.Default.Parse(System.Text.Encoding.UTF8.GetString(data), _descriptorFor(typeof(T)));
			}

			return (T)_parserFor(typeof(T)).ParseFrom(data.ToArray());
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

		if (value is not IMessage protoMessage)
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, TypeNotIMessageFormat, type.Name));
		}

		try
		{
			if (_wireFormat == ProtobufWireFormat.Json)
			{
				var json = JsonFormatter.Default.Format(protoMessage);
				return Encoding.UTF8.GetBytes(json);
			}

			return protoMessage.ToByteArray();
		}
		catch (SerializationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw SerializationException.WrapObject(type, "serialize", ex);
		}
	}

	/// <inheritdoc />
	public object DeserializeObject(ReadOnlySpan<byte> data, Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		if (!typeof(IMessage).IsAssignableFrom(type))
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, TypeNotIMessageFormat, type.Name));
		}

		try
		{
			if (_wireFormat == ProtobufWireFormat.Json)
			{
				var json = Encoding.UTF8.GetString(data);
				return JsonParser.Default.Parse(json, _descriptorFor(type));
			}

			return _parserFor(type).ParseFrom(data.ToArray());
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

	[RequiresUnreferencedCode(ReflectionMessage)]
	private static MessageParser GetParser(Type messageType)
	{
		var parserProperty = messageType.GetProperty("Parser", BindingFlags.Public | BindingFlags.Static);

		return parserProperty?.GetValue(null) as MessageParser
			   ?? throw new InvalidOperationException(
				   string.Format(CultureInfo.InvariantCulture, NoParserFoundFormat, messageType.Name));
	}

	[RequiresUnreferencedCode(ReflectionMessage)]
	private static MessageDescriptor GetDescriptor(Type messageType)
	{
		var descriptorProperty = messageType.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.Static);

		return descriptorProperty?.GetValue(null) as MessageDescriptor
			   ?? throw new InvalidOperationException(
				   string.Format(CultureInfo.InvariantCulture, NoParserFoundFormat, messageType.Name));
	}
}
