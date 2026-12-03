// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Shared.Helpers;

/// <summary>What happened when one registration method was called alone and the host was started.</summary>
public enum RegistrationOutcome
{
	/// <summary>The host built with container validation on and passed start-up validation.</summary>
	Starts,

	/// <summary>
	/// The host built, and start-up validation refused it with a message of the framework's own. A
	/// registration that needs something only the application can choose is allowed to end here.
	/// </summary>
	RefusedAtStartup,

	/// <summary>The registration call itself refused its arguments.</summary>
	RefusedAtRegistration,

	/// <summary>
	/// The container could not construct a service the method registered: it registered a component
	/// without a dependency of that component. This is the defect the probe exists to find.
	/// </summary>
	CannotBeConstructed,
}

/// <summary>
/// Calls each public <c>Add*</c> registration method of an assembly alone, on a real host with nothing else
/// registered but logging, and reports whether the host can start.
/// </summary>
/// <remarks>
/// <para>
/// The generic host validates its container only in the Development environment. A registration method
/// that registers a service and not that service's dependency therefore passes every environment a
/// framework's own tests usually run in and fails on the first resolve in the application's. Calling each
/// method alone removes the other registrations that would otherwise supply the dependency by accident.
/// </para>
/// <para>
/// Only a method that can be called without choosing anything is probed: every parameter after the service
/// collection has a default, or is a delegate returning nothing, which is given a delegate that does
/// nothing. Generic methods and methods that need a value are reported by <see cref="Enumerate"/> as not
/// callable and are counted, never silently dropped. Hosted services are not started, because a default
/// address in an options type would be dialled.
/// </para>
/// </remarks>
public static class RegistrationProbe
{
	/// <summary>Lists the public <c>Add*</c> extension methods on <see cref="IServiceCollection"/> in an assembly.</summary>
	/// <param name="assembly">The assembly to enumerate.</param>
	/// <returns>Each method with whether the probe can call it.</returns>
	public static IReadOnlyList<(MethodInfo Method, bool Callable)> Enumerate(Assembly assembly)
	{
		ArgumentNullException.ThrowIfNull(assembly);

		return [.. assembly.GetExportedTypes()
			.Where(static t => t.IsAbstract && t.IsSealed)
			.SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
			.Where(static m => m.Name.StartsWith("Add", StringComparison.Ordinal)
				&& m.IsDefined(typeof(ExtensionAttribute), inherit: false)
				&& m.GetParameters()[0].ParameterType == typeof(IServiceCollection))
			.OrderBy(Describe, StringComparer.Ordinal)
			.Select(static m => (m, IsCallable(m)))];
	}

	/// <summary>Names a method the way a theory row shows it.</summary>
	/// <param name="method">The registration method.</param>
	/// <returns>The declaring type, method name and parameter types.</returns>
	public static string Describe(MethodInfo method)
	{
		ArgumentNullException.ThrowIfNull(method);

		var parameters = string.Join(",", method.GetParameters().Skip(1).Select(static p => p.ParameterType.Name));
		return $"{method.DeclaringType!.Name}.{method.Name}({parameters})";
	}

	/// <summary>Calls one registration method alone and reports whether the host can start.</summary>
	/// <param name="method">A method <see cref="Enumerate"/> reported as callable.</param>
	/// <returns>The outcome, and the message of whatever refused the host.</returns>
	public static (RegistrationOutcome Outcome, string Detail) Run(MethodInfo method)
	{
		ArgumentNullException.ThrowIfNull(method);

		IHost host;
		try
		{
			host = StartupComposition.Build(services =>
			{
				try
				{
					_ = method.Invoke(null, Arguments(method, services));
				}
				catch (TargetInvocationException ex) when (ex.InnerException is not null)
				{
					throw new RegistrationRefusedException(ex.InnerException);
				}
			});
		}
		catch (RegistrationRefusedException ex)
		{
			return (RegistrationOutcome.RefusedAtRegistration, ex.InnerException!.Message);
		}
		catch (Exception ex) when (ex is AggregateException or InvalidOperationException)
		{
			return (RegistrationOutcome.CannotBeConstructed, First(ex).Message);
		}

		using (host)
		{
			try
			{
				_ = host.Services.ValidateStartupGates();
			}
			catch (Exception ex)
			{
				// A start-up check that cannot itself be constructed is the same defect one step later.
				var first = First(ex);
				var unresolved = first.Message.Contains("Unable to resolve service", StringComparison.Ordinal)
					|| first.Message.Contains("No service for type", StringComparison.Ordinal)
					|| first.Message.Contains("A suitable constructor", StringComparison.Ordinal);

				return (unresolved ? RegistrationOutcome.CannotBeConstructed : RegistrationOutcome.RefusedAtStartup, first.Message);
			}
		}

		return (RegistrationOutcome.Starts, string.Empty);
	}

	/// <summary>Runs every callable registration method of an assembly, each alone.</summary>
	/// <param name="assembly">The assembly to survey.</param>
	/// <returns>One row per method; a method the probe cannot call has no outcome.</returns>
	public static IReadOnlyList<(string Name, RegistrationOutcome? Outcome, string Detail)> Survey(Assembly assembly) =>
		[.. Enumerate(assembly).Select(static row =>
		{
			if (!row.Callable)
			{
				return (Describe(row.Method), (RegistrationOutcome?)null, "needs an argument only the application can supply");
			}

			var (outcome, detail) = Run(row.Method);
			return (Describe(row.Method), (RegistrationOutcome?)outcome, detail);
		})];

	private static Exception First(Exception exception) =>
		exception is AggregateException { InnerExceptions.Count: > 0 } aggregate ? First(aggregate.InnerExceptions[0]) : exception;

	private static bool IsCallable(MethodInfo method) =>
		!method.IsGenericMethodDefinition
		&& method.GetParameters().Skip(1).All(static p => p.HasDefaultValue || IsActionLike(p.ParameterType));

	private static bool IsActionLike(Type type) =>
		typeof(Delegate).IsAssignableFrom(type) && type.GetMethod("Invoke")?.ReturnType == typeof(void);

	private static object?[] Arguments(MethodInfo method, IServiceCollection services)
	{
		var parameters = method.GetParameters();
		var arguments = new object?[parameters.Length];
		arguments[0] = services;
		for (var i = 1; i < parameters.Length; i++)
		{
			var parameter = parameters[i];
			if (parameter.HasDefaultValue)
			{
				arguments[i] = parameter.DefaultValue;
				continue;
			}

			var inputs = parameter.ParameterType.GetMethod("Invoke")!.GetParameters()
				.Select(static p => Expression.Parameter(p.ParameterType))
				.ToArray();
			arguments[i] = Expression.Lambda(parameter.ParameterType, Expression.Empty(), inputs).Compile();
		}

		return arguments;
	}

	private sealed class RegistrationRefusedException(Exception inner) : Exception(inner.Message, inner);
}
