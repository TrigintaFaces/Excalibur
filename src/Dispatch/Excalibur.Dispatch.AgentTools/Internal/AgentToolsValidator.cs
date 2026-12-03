// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// Refuses to start an application whose tools cannot work, and reports every problem of every tool at once.
/// </summary>
internal sealed class AgentToolsValidator(AgentToolRuntime runtime, IServiceProvider services) : IValidateOptions<AgentToolsOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, AgentToolsOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		if (options.MaxResultBytes <= 0)
		{
			failures.Add($"{nameof(AgentToolsOptions)}.{nameof(AgentToolsOptions.MaxResultBytes)} must be greater than zero.");
		}

		if (options.CallerResolutionTimeout <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(AgentToolsOptions)}.{nameof(AgentToolsOptions.CallerResolutionTimeout)} must be greater than zero.");
		}

		if (services.GetService<IServiceProviderIsService>() is { } isService && !isService.IsService(typeof(IAgentToolCallerResolver)))
		{
			failures.Add(
				"No caller resolver is registered, so no tool can establish who it runs for. Call UseCallerResolver<T>() "
				+ "(or the delegate overload) inside AddAgentTools. There is no default and no anonymous mode.");
		}

		var registry = runtime.Registry;
		var handlers = services.GetService<IHandlerRegistry>();
		var inspectors = services.GetServices<IGrantRequirementInspector>().ToArray();

		JsonSerializerOptions? json = null;
		if (registry.Resolver is null
			&& services.GetKeyedService<IJsonTypeInfoResolver>(EventSerializationDefaults.TypeInfoResolverServiceKey) is null
			&& !JsonSerializer.IsReflectionEnabledByDefault)
		{
			failures.Add(
				"No JSON contract is available for tools: reflection-based serialization is off in this application and no "
				+ "source-generated context was supplied. Pass your JsonSerializerContext to UseJsonTypeInfoResolver inside AddAgentTools.");
		}
		else
		{
			json = runtime.JsonOptions;
		}

		var names = new Dictionary<string, Type>(StringComparer.Ordinal);
		foreach (var tool in registry.Tools)
		{
			var label = string.IsNullOrWhiteSpace(tool.Name) ? $"(unnamed tool for {tool.MessageType})" : tool.Name!;

			if (string.IsNullOrWhiteSpace(tool.Name))
			{
				failures.Add($"Tool for '{tool.MessageType}': no name. Set {nameof(AgentToolOptions)}.{nameof(AgentToolOptions.Name)}.");
			}
			else if (!IsValidName(tool.Name))
			{
				failures.Add($"Tool '{label}': the name must be 1 to 64 characters from letters, digits, underscore and hyphen.");
			}
			else if (!names.TryAdd(tool.Name, tool.MessageType))
			{
				failures.Add($"Tool '{label}': the name is used by both '{names[tool.Name]}' and '{tool.MessageType}'. A model cannot address either.");
			}

			if (string.IsNullOrWhiteSpace(tool.Description))
			{
				failures.Add(
					$"Tool '{label}': no description. A model cannot choose a tool it cannot read about. Set Description on the "
					+ "attribute or the options, add [Description] to the message type, or document it with a <summary>.");
			}

			if (handlers is null)
			{
				failures.Add($"Tool '{label}': Dispatch is not registered, so nothing can handle '{tool.MessageType}'.");
			}
			else if (!handlers.TryGetHandler(tool.MessageType, out _))
			{
				failures.Add($"Tool '{label}': no handler is registered for '{tool.MessageType}'.");
			}

			foreach (var inspector in inspectors)
			{
				if (inspector.RequiresGrant(tool.MessageType))
				{
					failures.Add(
						$"Tool '{label}': '{tool.MessageType}' is authorized by grants, and grant-authorized tools are not supported yet. "
						+ "Tools authorized by roles or policies are. Remove the tool, or authorize the message another way.");
					break;
				}
			}

			if (json is not null)
			{
				CheckContract(json, tool.MessageType, label, "its message", registry, failures);
				if (tool.ResponseType is { } responseType)
				{
					CheckContract(json, responseType, label, "its result", registry, failures);
				}
			}
		}

		return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
	}

	private static bool IsValidName(string name)
	{
		if (name.Length is 0 or > 64)
		{
			return false;
		}

		foreach (var character in name)
		{
			if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
			{
				return false;
			}
		}

		return true;
	}

	private static void CheckContract(
		JsonSerializerOptions json, Type type, string label, string role, AgentToolRegistry registry, List<string> failures)
	{
		var declaredEnums = new HashSet<Type>();
		foreach (var converter in registry.EnumConverters)
		{
			if (converter.Type is { } enumType)
			{
				_ = declaredEnums.Add(enumType);
			}
		}

		Walk(json, type, label, role, declaredEnums, [], failures);
	}

	private static void Walk(
		JsonSerializerOptions json, Type type, string label, string role, HashSet<Type> declaredEnums, List<Type> path, List<string> failures)
	{
		type = Nullable.GetUnderlyingType(type) ?? type;

		if (type == typeof(object))
		{
			failures.Add($"Tool '{label}': {role} has a member typed 'object'. Its values would be written by their run-time type, so there is no contract to show a model. Give the member a concrete type.");
			return;
		}

		if (type.IsEnum)
		{
			if (!declaredEnums.Contains(type))
			{
				failures.Add(
					$"Tool '{label}': {role} uses the enum '{type}', which is not declared for tools. Call UseEnum<{type.Name}>() on the tool's "
					+ "options. The generated registration does this for an attributed message; an explicit AddTool call must do it itself.");
			}

			return;
		}

		if (path.Contains(type))
		{
			failures.Add($"Tool '{label}': {role} contains the recursive type '{type}'. A recursive type is not supported as a tool argument or result.");
			return;
		}

		var typeInfo = AgentToolJson.FindTypeInfo(json, type);
		if (typeInfo is null)
		{
			failures.Add(
				$"Tool '{label}': the JSON contract does not describe '{type}' (needed by {role}). Add [JsonSerializable(typeof({type.Name}))] to your "
				+ "JsonSerializerContext and pass that context to UseJsonTypeInfoResolver.");
			return;
		}

		if (typeInfo.PolymorphismOptions is not null)
		{
			failures.Add($"Tool '{label}': '{type}' (in {role}) is polymorphic. Polymorphic types are not supported as tool arguments or results.");
			return;
		}

		path.Add(type);
		switch (typeInfo.Kind)
		{
			case JsonTypeInfoKind.Object:
				foreach (var property in typeInfo.Properties)
				{
					if (property.IsExtensionData)
					{
						failures.Add($"Tool '{label}': '{type}' (in {role}) has an extension-data member, which accepts every unknown argument. Remove it from the tool message.");
						continue;
					}

					if (property.CustomConverter is not null)
					{
						failures.Add($"Tool '{label}': member '{property.Name}' of '{type}' (in {role}) uses a custom converter. The schema cannot describe what a custom converter accepts. Remove the converter.");
						continue;
					}

					Walk(json, property.PropertyType, label, role, declaredEnums, path, failures);
				}

				break;
			case JsonTypeInfoKind.Enumerable when typeInfo.ElementType is { } elementType:
				Walk(json, elementType, label, role, declaredEnums, path, failures);
				break;
			case JsonTypeInfoKind.Dictionary:
				if (typeInfo.KeyType is { } keyType && keyType != typeof(string))
				{
					failures.Add($"Tool '{label}': '{type}' (in {role}) is a dictionary whose keys are not strings. Only string keys are supported.");
				}
				else if (typeInfo.ElementType is { } valueType)
				{
					Walk(json, valueType, label, role, declaredEnums, path, failures);
				}

				break;
		}

		path.RemoveAt(path.Count - 1);
	}
}
