// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Caching;

/// <summary>
/// Default implementation of cache key builder that creates consistent cache keys for dispatch actions. Uses JSON serialization for
/// generating stable keys based on action content.
/// </summary>
/// <param name="serializer"> The JSON serializer for creating consistent keys from action data. </param>
/// <param name="logger"> Optional logger for reporting cache key generation issues. </param>
public sealed partial class DefaultCacheKeyBuilder(DispatchJsonSerializer serializer, ILogger<DefaultCacheKeyBuilder>? logger = null) : ICacheKeyBuilder
{
	private const int ReflectionFallbackEventId = 2550;
	private const int SerializationFallbackEventId = 2551;
	private const int IncompleteIdentityEventId = 2552;

	// Unreachable from SegmentedKey.Escape, which always encodes '%' as "%25".
	private const string MissingIdentitySegment = "%";

	private static readonly ConcurrentDictionary<Type, bool> LossyIdentityTypes = new();
	private readonly ILogger<DefaultCacheKeyBuilder> _logger = logger ?? NullLogger<DefaultCacheKeyBuilder>.Instance;

	/// <summary>
	/// Whether a non-<see cref="ICacheable"/> action may be keyed by reflection-based serialization: only where the runtime
	/// supports it (dynamic code, and System.Text.Json reflection enabled), the feature switches
	/// <see cref="DispatchJsonSerializer"/> uses. Under Native AOT or a trimmed publish it is off and such an action is not
	/// cached; an action opts into caching there by declaring <see cref="ICacheable"/> and stating its own key.
	/// </summary>
	internal static readonly bool ReflectionDerivedKeysSupported =
		RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault;

	/// <summary>
	/// Gets a value indicating whether this instance derives keys for non-<see cref="ICacheable"/> actions by serialization.
	/// Tests set it to exercise the Native AOT behaviour on a JIT runtime.
	/// </summary>
	internal bool ReflectionDerivedKeysEnabled { get; init; } = ReflectionDerivedKeysSupported;

	/// <inheritdoc />
	/// <remarks>
	/// AOT-safe by default: a declared <see cref="ICacheable"/> key needs no reflection, and the serialization-derived key for
	/// any other action is taken only where reflection-based serialization is supported.
	/// </remarks>
	public string? CreateKey(IDispatchAction action, IMessageContext context)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);

		// Resolve the base key. A null result means "no derivable cache identity" — the caller skips caching.
		// Key building is infallible: a reflection failure, an unresolvable ICacheable<T> key, an unnamed runtime
		// type, or an unserializable action all yield null (skip) — never an exception, and never a fabricated key
		// (no identity hash, no serialize-guess on the reflection-failure path).
		var baseKey = ResolveBaseKey(action);
		if (baseKey is null)
		{
			return null;
		}

		return Hash(BuildIdentityKey(baseKey, context.GetTenantId(), context.GetUserId()));
	}

	/// <inheritdoc />
	public string CreateKey(string logicalKey, string? tenantId, string? userId)
	{
		ArgumentException.ThrowIfNullOrEmpty(logicalKey);

		// Apply the SAME identity-folding + hashing transform as the store path so a direct-key invalidation
		// targets the exact stored key. A raw logical key can never equal the stored SHA256(tenant:user:key).
		return Hash(BuildIdentityKey(logicalKey, tenantId, userId));
	}

	/// <summary>
	/// Folds a base key with the tenant/user identity into the canonical pre-hash key form
	/// (<c>{tenant}:{user}:{baseKey}</c>), applying the same defaults as the store path.
	/// </summary>
	private static string BuildIdentityKey(string baseKey, string? tenantId, string? userId)
	{
		// Composed, not interpolated. TWO of these three terms are consumer-supplied identities and the
		// result is then hashed, so a raw join lets one tenant's identity absorb the separator and land
		// on another tenant's key -- serving one tenant a response cached for another. The hash makes
		// that collision unrecoverable rather than merely visible.
		//
		// A MISSING tenant or user is the reserved segment below, written raw. Every present identity goes
		// through SegmentedKey.Escape, which turns '%' into "%25", so no real identifier can encode to a lone
		// '%'. A readable default ("global", "anonymous") was a value a real tenant or user could carry, and
		// then an untenanted call shared its entries.
		return string.Concat(
			EncodeIdentity(tenantId),
			SegmentedKey.Separator.ToString(),
			EncodeIdentity(userId),
			SegmentedKey.Separator.ToString(),
			SegmentedKey.Escape(baseKey));
	}

	private static string EncodeIdentity(string? identity) =>
		identity is null ? MissingIdentitySegment : SegmentedKey.Escape(identity);

	/// <summary>
	/// Resolves the base cache key for <paramref name="action" />, or <see langword="null" /> when no cache
	/// identity can be derived (the caller then skips caching).
	/// </summary>
	/// <param name="action"> The action to derive a base key for. </param>
	/// <returns>
	/// The base key, or <see langword="null" /> when the action declares <c>ICacheable&lt;T&gt;</c> but its key
	/// cannot be resolved, when the runtime type has no <see cref="System.Type.FullName" />, or when a
	/// non-cacheable action cannot be serialized. Never throws for a "cannot derive a key" condition.
	/// </returns>
	private string? ResolveBaseKey(IDispatchAction action)
	{
		switch (TryGetDeclaredCacheKey(action, out var cacheKey))
		{
			case CacheKeySource.Declared:
				return cacheKey;

			case CacheKeySource.KeyUnresolved:
				// The action declared ICacheable<T> but its key could not be resolved. Skip caching — never
				// fabricate a key (no identity hash, no serialize-guess): the action explicitly declared that
				// default serialization is NOT its cache identity, so guessing one risks a false cross-request hit.
				return null;

			case CacheKeySource.NotCacheable when !ReflectionDerivedKeysEnabled:
				// Native AOT / trimmed: no reflection-based key. Skip caching rather than guess one.
				return null;

			default:
				// Not ICacheable: derive a content-stable key from serialization. Fail open — an unnamed or
				// unserializable action yields null (skip) rather than failing the request. Reached only when
				// ReflectionDerivedKeysEnabled, which is off unless dynamic code and STJ reflection are supported.
				// The switches are tested again here, inline, because the ahead-of-time compiler removes a branch
				// only when its condition is a feature switch it can substitute; a value read from a field is not.
				if (!RuntimeFeature.IsDynamicCodeSupported || !JsonSerializer.IsReflectionEnabledByDefault)
				{
					return null;
				}

#pragma warning disable IL2026, IL3050 // Guarded by the feature switches tested immediately above.
				var actionType = action.GetType();
				var fullName = actionType.FullName;
				if (fullName is null)
				{
					return null;
				}

				if (SerializationIsLossyForIdentity(actionType))
				{
					// Serialization cannot see all of this action's state, so a key derived from it would be
					// shared by two actions that can produce different results. Skip caching for the same reason
					// as the KeyUnresolved branch: never fabricate a key. An action in this shape opts back
					// into caching by declaring ICacheable<T> and stating its own identity.
					LogIncompleteIdentity(actionType.Name);
					return null;
				}

				try
				{
					return $"dispatch:{fullName}:{serializer.Serialize(action, action.GetType())}";
				}
				catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
				{
					LogSerializationFallback(action.GetType().Name, ex.GetType().Name);
					return null;
				}
#pragma warning restore IL2026, IL3050
		}
	}

	/// <summary>
	/// Determines whether JSON serialization of <paramref name="type" /> omits state that could change the
	/// result, which would make a serialization-derived cache key an incomplete identity.
	/// </summary>
	/// <remarks>
	/// Three exclusions are treated as identity-losing, because each hides caller-supplied state from the
	/// serialized form: a member marked <see cref="JsonIgnoreAttribute" /> (with any condition other than
	/// <see cref="JsonIgnoreCondition.Never" />), a public property with no public getter, and a converter
	/// declared on the type itself (its output is opaque here, so completeness cannot be established).
	/// Non-public state is deliberately NOT treated as lossy: every auto-property has a private backing
	/// field, so that test would disable caching for essentially every action.
	/// </remarks>
	/// <param name="type"> The runtime action type. </param>
	/// <returns> <see langword="true" /> when a complete identity cannot be derived from serialization. </returns>
	[RequiresUnreferencedCode("Inspects the action type's members to decide whether serialization captures its full identity")]
	private static bool SerializationIsLossyForIdentity(Type type) =>
		// The answer is a property of the TYPE, so it is resolved once per type — CreateKey is a hot path.
		LossyIdentityTypes.GetOrAdd(
			type,
			static t => t.GetCustomAttribute<JsonConverterAttribute>(inherit: true) is not null
				|| Array.Exists(
					t.GetProperties(BindingFlags.Public | BindingFlags.Instance),
					static p => p.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: not JsonIgnoreCondition.Never }
						|| p.GetMethod is null or { IsPublic: false })
				|| Array.Exists(
					t.GetFields(BindingFlags.Public | BindingFlags.Instance),
					static f => f.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: not JsonIgnoreCondition.Never }));

	/// <summary>
	/// Detects an <c>ICacheable&lt;T&gt;</c> implementation via reflection and invokes <c>GetCacheKey()</c>, handling
	/// generic type variance by inspecting the action's interfaces at runtime.
	/// </summary>
	/// <param name="action"> The action to inspect. </param>
	/// <param name="cacheKey"> The resolved cache key when the result is <see cref="CacheKeySource.Declared" />; otherwise <see langword="null" />. </param>
	/// <returns> How the action's cache identity was (or was not) resolved. </returns>
	private CacheKeySource TryGetDeclaredCacheKey(IDispatchAction action, out string? cacheKey)
	{
		if (action is not ICacheable cacheable)
		{
			cacheKey = null;
			return CacheKeySource.NotCacheable;
		}

		try
		{
			if (cacheable.GetCacheKey() is { } key)
			{
				cacheKey = key;
				return CacheKeySource.Declared;
			}

			// Declared cacheable but returned no key. This is NOT the same as throwing: the action opted
			// in and then declined to name itself, so the serialization fallback derives a content-stable
			// key. Only a THROWING key builder skips caching, because that is the case where we cannot
			// tell whether a key exists.
			cacheKey = null;
			return CacheKeySource.NotCacheable;
		}
		catch (Exception ex) when (ex is InvalidOperationException
								or MemberAccessException
								or TypeLoadException
								or NotSupportedException
								or FormatException)
		{
			// The action declared itself cacheable and its own key builder threw. Skip caching -- do NOT
			// fabricate a key (no identity hash, no serialize-guess), which would risk a false
			// cross-request cache hit between two different requests of the same type.
			LogReflectionFallback(action.GetType().Name, ex.GetType().Name);
			cacheKey = null;
			return CacheKeySource.KeyUnresolved;
		}
	}

	/// <summary> Describes how a cache key was (or was not) resolved for an action. </summary>
	private enum CacheKeySource
	{
		/// <summary> The action declares <c>ICacheable&lt;T&gt;</c> and its key was resolved. </summary>
		Declared,

		/// <summary> The action is not <c>ICacheable&lt;T&gt;</c>; derive a content key from serialization. </summary>
		NotCacheable,

		/// <summary> The action declares <c>ICacheable&lt;T&gt;</c> but reflection failed; skip caching. </summary>
		KeyUnresolved,
	}

	[LoggerMessage(ReflectionFallbackEventId, LogLevel.Debug,
		"Reflection failed for ICacheable<T> on type {TypeName} ({ExceptionType}). Skipping caching (no cache key).")]
	private partial void LogReflectionFallback(string typeName, string exceptionType);

	[LoggerMessage(SerializationFallbackEventId, LogLevel.Debug,
		"Serialization failed building a cache key for type {TypeName} ({ExceptionType}). Skipping caching (no cache key).")]
	private partial void LogSerializationFallback(string typeName, string exceptionType);

	[LoggerMessage(IncompleteIdentityEventId, LogLevel.Debug,
		"Serialization cannot capture the full identity of type {TypeName} (ignored or non-serialized members). Skipping caching (no cache key).")]
	private partial void LogIncompleteIdentity(string typeName);

	private static string Hash(string input)
	{
		var bytes = Encoding.UTF8.GetBytes(input);
		var hash = SHA256.HashData(bytes);
		// Byte-for-byte identical to the substitution this replaced -- verified across every length
		// from 0 to 256 bytes and on the hash shape fed here -- so keys written by earlier versions
		// still resolve. That equivalence is the whole reason this could be swapped: a cache key is
		// persisted, and an encoder that differed by one character would strand every existing entry.
		return Base64Url.EncodeToString(hash);
	}
}
