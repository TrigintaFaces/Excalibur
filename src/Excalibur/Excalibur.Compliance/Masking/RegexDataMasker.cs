// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Excalibur.Compliance.Masking;

/// <summary>
/// Regex-based implementation of <see cref="IDataMasker"/> for PII/PHI data masking.
/// </summary>
/// <remarks>
/// <para>
/// This implementation reuses static standard regex instances with timeout guards.
/// </para>
/// <para>
/// PERF-004's less-than-2% message-processing overhead is a design target,
/// not a verified measurement for this implementation.
/// </para>
/// </remarks>
public sealed class RegexDataMasker : IDataMasker
{
	private static readonly RegexOptions SafeRegexOptions =
		RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

	private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

	// Standard regex instances reused across calls.
	private static readonly Regex EmailPattern = new(
		@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}",
		SafeRegexOptions,
		RegexTimeout);

	private static readonly Regex PhonePattern = new(
		@"\b\d{3}[-.\s]?\d{3}[-.\s]?\d{4}\b",
		SafeRegexOptions,
		RegexTimeout);

	private static readonly Regex SsnPattern = new(
		@"\b\d{3}-\d{2}-\d{4}\b",
		SafeRegexOptions,
		RegexTimeout);

	private static readonly Regex CardPattern = new(
		@"\b\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4}\b",
		SafeRegexOptions,
		RegexTimeout);

	private static readonly Regex IpPattern = new(
		@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b",
		SafeRegexOptions,
		RegexTimeout);

	private static readonly Regex DobPattern = new(
		@"\b(0?[1-9]|1[0-2])[-/](0?[1-9]|[12]\d|3[01])[-/](19|20)\d{2}\b",
		SafeRegexOptions,
		RegexTimeout);

	private readonly MaskingRules _defaultRules;
	private readonly JsonSerializerOptions _jsonOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="RegexDataMasker"/> class.
	/// </summary>
	public RegexDataMasker() : this(MaskingRules.Default) { }

	/// <summary>
	/// Initializes a new instance of the <see cref="RegexDataMasker"/> class with custom default rules.
	/// </summary>
	/// <param name="defaultRules">The default masking rules to use.</param>
	public RegexDataMasker(MaskingRules defaultRules)
	{
		_defaultRules = defaultRules ?? MaskingRules.Default;
		_jsonOptions = new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
	}

	/// <inheritdoc/>
	public string Mask(string input, MaskingRules rules)
	{
		if (string.IsNullOrEmpty(input))
		{
			return input;
		}

		ArgumentNullException.ThrowIfNull(rules);

		var result = input;

		if (rules.MaskEmail)
		{
			result = MaskEmails(result, rules.MaskCharacter);
		}

		if (rules.MaskPhone)
		{
			result = MaskPhones(result, rules.MaskCharacter);
		}

		if (rules.MaskSsn)
		{
			result = MaskSsns(result, rules.MaskCharacter);
		}

		if (rules.MaskCardNumber)
		{
			result = MaskCards(result, rules.MaskCharacter);
		}

		if (rules.MaskIpAddress)
		{
			result = MaskIps(result, rules.MaskCharacter);
		}

		if (rules.MaskDateOfBirth)
		{
			result = MaskDobs(result, rules.MaskCharacter);
		}

		return result;
	}

	/// <inheritdoc/>
	public string MaskAll(string input) => Mask(input, _defaultRules);

	/// <inheritdoc/>
	[RequiresUnreferencedCode(
		"Object masking uses JSON serialization which may require preserved members for the runtime type.")]
	[RequiresDynamicCode(
		"Object masking uses JSON serialization which may require dynamic code generation.")]
	public T MaskObject<T>(T obj) where T : class
	{
		if (obj is null)
		{
			return obj!;
		}

		// Serialize to a JSON tree, replace every marked value wholesale, pattern-mask what remains, and
		// deserialize back. The original object is never modified.
		var node = JsonSerializer.SerializeToNode(obj, GetMaskRootType(obj), _jsonOptions);
		MaskMarkedValues(node, GetMaskRootType(obj), depth: 0);
		var maskedJson = MaskAll(node?.ToJsonString(_jsonOptions) ?? "null");
		return JsonSerializer.Deserialize<T>(maskedJson, _jsonOptions)!;
	}

	/// <inheritdoc/>
	public T MaskObject<T>(T obj, JsonTypeInfo<T> typeInfo) where T : class
	{
		ArgumentNullException.ThrowIfNull(typeInfo);
		if (obj is null)
		{
			return obj!;
		}

		var node = JsonSerializer.SerializeToNode(obj, typeInfo);
		MaskMarkedValues(node, typeInfo, depth: 0);
		return JsonSerializer.Deserialize(MaskAll(node?.ToJsonString() ?? "null"), typeInfo)!;
	}

	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2072:UnrecognizedReflectionPattern",
		Justification = "object.GetType() over a consumer instance carries no DAM guarantee. Masking discovers "
			+ "[PersonalData(MaskInLogs)]/[Sensitive(MaskInLogs)] properties by reflection, which is why "
			+ "MaskObject is annotated RequiresUnreferencedCode; a consumer trimming those annotations away "
			+ "gets fewer masked fields, so annotated types must be rooted.")]
	private static Type GetMaskRootType(object instance) => instance.GetType();

	private static string MaskEmails(string input, char maskChar)
	{
		return EmailPattern.Replace(input, match =>
		{
			var email = match.Value;
			var atIndex = email.IndexOf('@', StringComparison.Ordinal);
			if (atIndex <= 1)
			{
				return new string(maskChar, email.Length);
			}

			// Keep first char of local part, mask middle, keep @domain structure
			var local = email[..atIndex];
			var domain = email[(atIndex + 1)..];
			var dotIndex = domain.LastIndexOf('.');

			if (dotIndex <= 1)
			{
				return
					$"{local[0]}{new string(maskChar, 3)}@{new string(maskChar, 3)}.{(dotIndex > 0 ? domain[(dotIndex + 1)..] : domain)}";
			}

			var domainName = domain[..dotIndex];
			var tld = domain[(dotIndex + 1)..];
			return $"{local[0]}{new string(maskChar, 3)}@{domainName[0]}{new string(maskChar, 3)}.{tld}";
		});
	}

	private static string MaskPhones(string input, char maskChar)
	{
		return PhonePattern.Replace(input, match =>
		{
			var phone = match.Value;
			// Keep last 4 digits visible
			var digits = phone.Where(char.IsDigit).ToArray();
			if (digits.Length < 4)
			{
				return new string(maskChar, phone.Length);
			}

			var last4 = new string(digits[^4..]);
			// Preserve separators
			var result = new char[phone.Length];
			var lastDigitPos = phone.Length - 1;
			var digitsFromEnd = 0;

			for (var i = phone.Length - 1; i >= 0; i--)
			{
				if (char.IsDigit(phone[i]))
				{
					result[i] = digitsFromEnd < 4 ? phone[i] : maskChar;
					digitsFromEnd++;
				}
				else
				{
					result[i] = phone[i];
				}
			}

			return new string(result);
		});
	}

	private static string MaskSsns(string input, char maskChar)
	{
		return SsnPattern.Replace(input, match =>
		{
			// 123-45-6789 -> ***-**-6789
			var ssn = match.Value;
			var parts = ssn.Split('-');
			if (parts.Length != 3)
			{
				return new string(maskChar, ssn.Length);
			}

			return $"{new string(maskChar, 3)}-{new string(maskChar, 2)}-{parts[2]}";
		});
	}

	private static string MaskCards(string input, char maskChar)
	{
		return CardPattern.Replace(input, match =>
		{
			// 4111-1111-1111-1111 -> ****-****-****-1111
			var card = match.Value;
			var digits = card.Where(char.IsDigit).ToArray();
			if (digits.Length < 4)
			{
				return new string(maskChar, card.Length);
			}

			var last4 = new string(digits[^4..]);
			var separator = card.Contains('-', StringComparison.Ordinal)
				? '-'
				: (card.Contains(' ', StringComparison.Ordinal) ? ' ' : '\0');

			if (separator != '\0')
			{
				return
					$"{new string(maskChar, 4)}{separator}{new string(maskChar, 4)}{separator}{new string(maskChar, 4)}{separator}{last4}";
			}

			return $"{new string(maskChar, 12)}{last4}";
		});
	}

	private static string MaskIps(string input, char maskChar)
	{
		return IpPattern.Replace(input, match =>
		{
			// 192.168.1.100 -> ***.***.***.100
			var ip = match.Value;
			var octets = ip.Split('.');
			if (octets.Length != 4)
			{
				return new string(maskChar, ip.Length);
			}

			return $"{new string(maskChar, 3)}.{new string(maskChar, 3)}.{new string(maskChar, 3)}.{octets[3]}";
		});
	}

	private static string MaskDobs(string input, char maskChar)
	{
		return DobPattern.Replace(input, match =>
		{
			// 12/25/1990 -> **/**/****
			var dob = match.Value;
			var separator = dob.Contains('/', StringComparison.Ordinal) ? '/' : '-';
			return $"{new string(maskChar, 2)}{separator}{new string(maskChar, 2)}{separator}{new string(maskChar, 4)}";
		});
	}

	/// <summary>
	/// Replaces the value of every marked property, at any depth, with mask characters. A marked value is
	/// personal data whatever it looks like, so it is never left to the pattern scan.
	/// </summary>
	[RequiresUnreferencedCode("Walks the properties of the runtime types in the graph by reflection.")]
	private void MaskMarkedValues(JsonNode? node, Type type, int depth)
	{
		// A depth bound, so a pathological type graph cannot recurse without limit.
		if (node is null || depth > 32)
		{
			return;
		}

		if (node is JsonArray array)
		{
			var elementType = ElementTypeOf(type);
			if (elementType is not null)
			{
				foreach (var item in array)
				{
					MaskMarkedValues(item, elementType, depth + 1);
				}
			}

			return;
		}

		if (node is not JsonObject json)
		{
			return;
		}

		var mask = new string(_defaultRules.MaskCharacter, 8);
		foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
		{
			if (prop.GetIndexParameters().Length != 0 ||
				!json.TryGetPropertyValue(JsonNameOf(prop), out var child) || child is null)
			{
				continue;
			}

			if (IsMarked(prop))
			{
				// Only a string can be replaced without changing the shape the type deserializes from.
				if (child is JsonValue value && value.TryGetValue<string>(out _))
				{
					json[JsonNameOf(prop)] = mask;
				}

				continue;
			}

			MaskMarkedValues(child, prop.PropertyType, depth + 1);
		}
	}

	/// <summary>
	/// The same walk as the reflection overload, driven by JSON metadata: the property names, nested types and
	/// marking attributes all come from <paramref name="typeInfo"/>.
	/// </summary>
	private void MaskMarkedValues(JsonNode? node, JsonTypeInfo typeInfo, int depth)
	{
		if (node is null || depth > 32)
		{
			return;
		}

		if (node is JsonArray array)
		{
			if (typeInfo.ElementType is { } elementType &&
				typeInfo.Options.TryGetTypeInfo(elementType, out var elementInfo))
			{
				foreach (var item in array)
				{
					MaskMarkedValues(item, elementInfo, depth + 1);
				}
			}

			return;
		}

		if (node is not JsonObject json || typeInfo.Kind != JsonTypeInfoKind.Object)
		{
			return;
		}

		var mask = new string(_defaultRules.MaskCharacter, 8);
		foreach (var prop in typeInfo.Properties)
		{
			if (!json.TryGetPropertyValue(prop.Name, out var child) || child is null)
			{
				continue;
			}

			if (IsMarked(prop.AttributeProvider))
			{
				if (child is JsonValue value && value.TryGetValue<string>(out _))
				{
					json[prop.Name] = mask;
				}

				continue;
			}

			if (typeInfo.Options.TryGetTypeInfo(prop.PropertyType, out var childInfo))
			{
				MaskMarkedValues(child, childInfo, depth + 1);
			}
		}
	}

	private static bool IsMarked(ICustomAttributeProvider? provider) =>
		provider is not null &&
		(provider.GetCustomAttributes(typeof(PersonalDataAttribute), inherit: true).OfType<PersonalDataAttribute>().Any(static a => a.MaskInLogs) ||
		 provider.GetCustomAttributes(typeof(SensitiveAttribute), inherit: true).OfType<SensitiveAttribute>().Any(static a => a.MaskInLogs));

	private static bool IsMarked(PropertyInfo prop) =>
		prop.GetCustomAttribute<PersonalDataAttribute>()?.MaskInLogs == true ||
		prop.GetCustomAttribute<SensitiveAttribute>()?.MaskInLogs == true;

	private string JsonNameOf(PropertyInfo prop) =>
		prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
		?? _jsonOptions.PropertyNamingPolicy?.ConvertName(prop.Name)
		?? prop.Name;

	[RequiresUnreferencedCode("Reads the element type of a collection type by reflection.")]
	private static Type? ElementTypeOf(Type type)
	{
		if (type.IsArray)
		{
			return type.GetElementType();
		}

		if (!typeof(IEnumerable).IsAssignableFrom(type))
		{
			return null;
		}

		foreach (var candidate in type.GetInterfaces().Append(type))
		{
			if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
			{
				return candidate.GetGenericArguments()[0];
			}
		}

		return null;
	}
}
