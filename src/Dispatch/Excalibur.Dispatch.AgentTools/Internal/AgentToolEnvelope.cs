// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// The one shape every tool returns to the model, and the schema that describes it.
/// </summary>
internal static class AgentToolEnvelope
{
	// The text is read by a model: an apostrophe is written as an apostrophe, not as an escape.
	private static readonly JsonWriterOptions WriterOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

	internal const string Completed = "completed";
	internal const string Accepted = "accepted";
	internal const string Duplicate = "duplicate";
	internal const string InFlight = "in_flight";
	internal const string Refused = "refused";
	internal const string Failed = "failed";

	internal const string RetryNever = "never";
	internal const string RetryLater = "later";
	internal const string RetryAfterFixingArguments = "after_fixing_arguments";

	internal const string InvalidArguments = "invalid_arguments";
	internal const string Unauthenticated = "unauthenticated";
	internal const string Forbidden = "forbidden";
	internal const string InvalidTenant = "invalid_tenant";
	internal const string ValidationFailed = "validation_failed";
	internal const string GrantAuthorizationUnsupported = "grant_authorization_unsupported";
	internal const string ResultTooLarge = "result_too_large";
	internal const string ResultUnavailable = "result_unavailable";

	/// <summary>The handler ran and its result is included.</summary>
	internal static JsonElement CompletedWith(ReadOnlySpan<byte> resultJson)
	{
		var buffer = new ArrayBufferWriter<byte>(resultJson.Length + 32);
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			writer.WriteStartObject();
			writer.WriteString("status", Completed);
			writer.WritePropertyName("result");
			if (resultJson.IsEmpty)
			{
				writer.WriteNullValue();
			}
			else
			{
				writer.WriteRawValue(resultJson, skipInputValidation: false);
			}

			writer.WriteEndObject();
		}

		return Parse(buffer);
	}

	/// <summary>The handler ran; its result cannot be shown. Still completed: the model must not run it again.</summary>
	internal static JsonElement CompletedWithout(string code, string message, string reference)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			writer.WriteStartObject();
			writer.WriteString("status", Completed);
			writer.WriteString("resultOmitted", code);
			writer.WriteString("message", message);
			writer.WriteString("retry", RetryNever);
			writer.WriteString("reference", reference);
			writer.WriteEndObject();
		}

		return Parse(buffer);
	}

	/// <summary>A status with no result and no error: accepted, duplicate, in flight.</summary>
	internal static JsonElement Status(string status, string message, string reference)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			writer.WriteStartObject();
			writer.WriteString("status", status);
			writer.WriteString("message", message);
			writer.WriteString("retry", RetryNever);
			writer.WriteString("reference", reference);
			writer.WriteEndObject();
		}

		return Parse(buffer);
	}

	/// <summary>Nothing ran (refused), or the handler declared a failure (failed).</summary>
	internal static JsonElement Error(
		string status,
		string code,
		string message,
		string retry,
		string reference,
		IReadOnlyList<KeyValuePair<string, string>>? members = null)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			writer.WriteStartObject();
			writer.WriteString("status", status);
			writer.WriteStartObject("error");
			writer.WriteString("code", code);
			writer.WriteString("message", message);
			if (members is { Count: > 0 })
			{
				writer.WriteStartArray("members");
				foreach (var member in members)
				{
					writer.WriteStartObject();
					writer.WriteString("name", member.Key);
					writer.WriteString("message", member.Value);
					writer.WriteEndObject();
				}

				writer.WriteEndArray();
			}

			writer.WriteEndObject();
			writer.WriteString("retry", retry);
			writer.WriteString("reference", reference);
			writer.WriteEndObject();
		}

		return Parse(buffer);
	}

	/// <summary>
	/// The schema of the envelope with the response's own schema under <c>result</c>, so the declared return
	/// schema is true for every outcome.
	/// </summary>
	internal static JsonElement Schema(JsonNode? resultSchema)
	{
		var properties = new JsonObject
		{
			["status"] = new JsonObject
			{
				["type"] = "string",
				["enum"] = new JsonArray(Completed, Accepted, Duplicate, InFlight, Refused, Failed),
			},
			["error"] = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject
				{
					["code"] = new JsonObject { ["type"] = "string" },
					["message"] = new JsonObject { ["type"] = "string" },
					["members"] = new JsonObject
					{
						["type"] = "array",
						["items"] = new JsonObject
						{
							["type"] = "object",
							["properties"] = new JsonObject
							{
								["name"] = new JsonObject { ["type"] = "string" },
								["message"] = new JsonObject { ["type"] = "string" },
							},
							["required"] = new JsonArray("name", "message"),
						},
					},
				},
				["required"] = new JsonArray("code", "message"),
			},
			["resultOmitted"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ResultTooLarge, ResultUnavailable) },
			["message"] = new JsonObject { ["type"] = "string" },
			["retry"] = new JsonObject
			{
				["type"] = "string",
				["enum"] = new JsonArray(RetryNever, RetryLater, RetryAfterFixingArguments),
			},
			["reference"] = new JsonObject { ["type"] = "string" },
		};

		if (resultSchema is not null)
		{
			properties["result"] = resultSchema;
		}

		var schema = new JsonObject
		{
			["type"] = "object",
			["properties"] = properties,
			["required"] = new JsonArray("status"),
		};

		return AgentToolJson.ToElement(schema);
	}

	private static JsonElement Parse(ArrayBufferWriter<byte> buffer)
	{
		using var document = JsonDocument.Parse(buffer.WrittenMemory);
		return document.RootElement.Clone();
	}
}
