// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text;
using System.Text.Json;

using Excalibur.Dispatch.Caching;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// The HybridCache serializer for <see cref="CachedValue"/>: the envelope round-trips by hand, the value is written only with
/// the metadata <see cref="CacheOptions.SerializerOptions"/> supplies, and the stored type name never selects a type.
/// </summary>
/// <remarks>
/// Every arm uses serializer options with the reflection resolver removed, which is what a trimmed or Native AOT host has.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachedValueHybridCacheSerializerShould
{
	private readonly CachedValueHybridCacheSerializer _serializer = Create();

	[Fact]
	public void Round_trip_every_envelope_field()
	{
		var stored = new CachedValue
		{
			Value = new CachedValueSourceGeneratedSerializationShould.ParcelView("p-1", 3),
			ShouldCache = true,
			HasExecuted = true,
			TypeName = typeof(CachedValueSourceGeneratedSerializationShould.ParcelView).AssemblyQualifiedName,
			ActionTypeName = "Probe/Probe.ParcelQuery",
			TagStamps = new Dictionary<string, string>(StringComparer.Ordinal) { ["orders"] = "v1", ["parcels"] = "v7" },
		};

		var read = RoundTrip(stored);

		read.ShouldCache.ShouldBeTrue();
		read.HasExecuted.ShouldBeTrue();
		read.TypeName.ShouldBe(stored.TypeName);
		read.ActionTypeName.ShouldBe("Probe/Probe.ParcelQuery");
		read.TagStamps.ShouldNotBeNull().ShouldBe(stored.TagStamps, ignoreOrder: true);
		var element = read.Value.ShouldBeOfType<JsonElement>("the middleware, not the serializer, types the value");
		element.GetProperty("Id").GetString().ShouldBe("p-1");
		element.GetProperty("Items").GetInt32().ShouldBe(3);
	}

	[Fact]
	public void Write_the_envelope_under_its_stable_property_names()
	{
		var json = Write(new CachedValue { Value = "x", ShouldCache = true, HasExecuted = true, TypeName = "System.String" });

		json.ShouldBe("""{"ShouldCache":true,"HasExecuted":true,"TypeName":"System.String","Value":"x"}""");
	}

	[Fact]
	public void Round_trip_a_null_value_and_omit_absent_names()
	{
		var json = Write(new CachedValue { ShouldCache = true, HasExecuted = true });
		json.ShouldBe("""{"ShouldCache":true,"HasExecuted":true,"Value":null}""");

		var read = RoundTrip(new CachedValue { ShouldCache = true, HasExecuted = true });
		read.Value.ShouldBeNull();
		read.TypeName.ShouldBeNull();
		read.ActionTypeName.ShouldBeNull();
		read.TagStamps.ShouldBeNull();
	}

	[Fact]
	public void Refuse_a_cacheable_value_the_options_cannot_describe()
	{
		_ = Should.Throw<NotSupportedException>(() => Write(new CachedValue
		{
			Value = new CachedValueSourceGeneratedSerializationShould.UndescribedView("x"),
			ShouldCache = true,
			HasExecuted = true,
		}));
	}

	[Fact]
	public void Write_a_non_cacheable_marker_without_its_value()
	{
		var json = Write(new CachedValue
		{
			Value = new CachedValueSourceGeneratedSerializationShould.UndescribedView("x"),
			ShouldCache = false,
			HasExecuted = true,
		});

		json.ShouldBe("""{"ShouldCache":false,"HasExecuted":true,"Value":null}""");
	}

	[Fact]
	public void Not_resolve_a_stored_type_name_even_when_it_names_a_type_in_the_host()
	{
		var hostType = typeof(CachedValueSourceGeneratedSerializationShould.ParcelView);
		var json = """{"ShouldCache":true,"HasExecuted":true,"TypeName":""" + JsonSerializer.Serialize(hostType.AssemblyQualifiedName)
			+ ""","Value":{"Id":"p-1","Items":3}}""";

		var read = Read(json);

		read.Value.ShouldBeOfType<JsonElement>("a name carried on the entry must never select the type it is read as");
		Type.GetType(read.TypeName!).ShouldBe(hostType, "control: the stored name does resolve, so the serializer declined to");
	}

	[Fact]
	public void Skip_a_property_it_does_not_know()
	{
		var read = Read("""{"Unknown":{"a":[1,2]},"ShouldCache":true,"HasExecuted":true,"Value":5}""");

		read.ShouldCache.ShouldBeTrue();
		read.Value.ShouldBeOfType<JsonElement>().GetInt32().ShouldBe(5);
	}

	[Fact]
	public void Reject_input_that_is_not_an_object()
	{
		_ = Should.Throw<JsonException>(() => Read("[1]"));
	}

	private static CachedValueHybridCacheSerializer Create()
	{
		var options = new CacheOptions();
		options.SerializerOptions.TypeInfoResolverChain.Clear();
		options.SerializerOptions.TypeInfoResolverChain.Add(CacheProbeJson.Default);
		return new CachedValueHybridCacheSerializer(MsOptions.Create(options));
	}

	private string Write(CachedValue value)
	{
		var buffer = new ArrayBufferWriter<byte>();
		_serializer.Serialize(value, buffer);
		return Encoding.UTF8.GetString(buffer.WrittenSpan);
	}

	private CachedValue Read(string json) => _serializer.Deserialize(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));

	private CachedValue RoundTrip(CachedValue value)
	{
		var buffer = new ArrayBufferWriter<byte>();
		_serializer.Serialize(value, buffer);
		return _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory));
	}
}
