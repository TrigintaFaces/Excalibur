// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Data.ElasticSearch.MaterializedViews;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Security;

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>
/// Source-generated JSON metadata for the documents this package stores for itself outside projection
/// management: dead letters, security audit and monitoring documents, materialized views, projection error
/// records and rebuild operations.
/// </summary>
/// <remarks>
/// <para>
/// The options reproduce what the client's default source serializer wrote for these documents, because that is
/// what existing indices hold and what the queries in this package name: camel-case property names, null values
/// omitted, enumerations as their names, numbers accepted from strings on read, and a floating-point value
/// always written with a fractional part. Changing any of them makes existing indices unreadable or changes the
/// stored bytes.
/// </para>
/// <para>
/// The primitive and collection entries cover the values of the free-form <c>object</c> dictionaries several of
/// these documents carry (details, metadata, context). On a host without reflection-based serialization a value
/// of any other type is refused with a <see cref="NotSupportedException"/> naming it.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	UseStringEnumConverter = true,
	IncludeFields = true,
	NumberHandling = JsonNumberHandling.AllowReadingFromString,
	Converters = [typeof(FractionalDoubleConverter), typeof(FractionalSingleConverter)])]
[JsonSerializable(typeof(DeadLetterDocument<object>))]
[JsonSerializable(typeof(SecurityAuditEvent))]
[JsonSerializable(typeof(SecurityMonitoringEvent))]
[JsonSerializable(typeof(SecurityAlert))]
[JsonSerializable(typeof(ThreatIndicator))]
[JsonSerializable(typeof(DetectedThreat))]
[JsonSerializable(typeof(ElasticsearchSecurityEvent))]
[JsonSerializable(typeof(AuthenticationEvent))]
[JsonSerializable(typeof(ElasticSearchMaterializedViewStore.MaterializedViewDocument))]
[JsonSerializable(typeof(ElasticSearchMaterializedViewStore.MaterializedViewPositionDocument))]
[JsonSerializable(typeof(ProjectionErrorRecord))]
[JsonSerializable(typeof(ProjectionRebuildManager.ProjectionRebuildOperationDocument))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class FrameworkDocumentJsonContext : JsonSerializerContext;

/// <summary>
/// The serializer options the framework's own documents are written and read with.
/// </summary>
internal static class FrameworkDocumentJson
{
	/// <summary>
	/// Gets the options built on <see cref="FrameworkDocumentJsonContext"/>. Where reflection-based serialization
	/// is available it also resolves a type the generated metadata does not cover, so a free-form value of an
	/// application type is written as the client's default source serializer wrote it.
	/// </summary>
	internal static JsonSerializerOptions Options { get; } = Create();

	/// <summary>Gets the metadata for one of the documents in <see cref="FrameworkDocumentJsonContext"/>.</summary>
	internal static JsonTypeInfo<T> For<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

	private static JsonSerializerOptions Create()
	{
		var options = new JsonSerializerOptions(FrameworkDocumentJsonContext.Default.Options);

		// Tested inline, so a trimmed or ahead-of-time compiled build drops the reflection resolver altogether.
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts use the generated metadata alone.
			options.Converters.Add(new JsonStringEnumConverter());
			options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
#pragma warning restore IL2026, IL3050
		}

		return options;
	}
}

/// <summary>
/// Writes a <see cref="double"/> with a fractional part even when it is a whole number, as the documents in
/// existing indices have it (<c>100.0</c>, not <c>100</c>).
/// </summary>
internal sealed class FractionalDoubleConverter : JsonConverter<double>
{
	public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
		reader.TokenType == JsonTokenType.String
			? double.Parse(reader.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture)
			: reader.GetDouble();

	public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
	{
		if (double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) < 1e15)
		{
			writer.WriteRawValue(value.ToString("0.0", CultureInfo.InvariantCulture), skipInputValidation: true);
			return;
		}

		writer.WriteNumberValue(value);
	}
}

/// <summary>The <see cref="float"/> counterpart of <see cref="FractionalDoubleConverter"/>.</summary>
internal sealed class FractionalSingleConverter : JsonConverter<float>
{
	public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
		reader.TokenType == JsonTokenType.String
			? float.Parse(reader.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture)
			: reader.GetSingle();

	public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
	{
		if (float.IsFinite(value) && value == MathF.Truncate(value) && MathF.Abs(value) < 1e7f)
		{
			writer.WriteRawValue(value.ToString("0.0", CultureInfo.InvariantCulture), skipInputValidation: true);
			return;
		}

		writer.WriteNumberValue(value);
	}
}
