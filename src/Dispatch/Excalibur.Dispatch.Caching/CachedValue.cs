// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Caching;

/// <summary>
/// The entry the caching middleware stores in <see cref="Microsoft.Extensions.Caching.Hybrid.HybridCache"/> for one cached result.
/// </summary>
/// <remarks>
/// <para>
/// The caching registration serializes this type through its own HybridCache serializer, not through reflection-based
/// System.Text.Json. <see cref="Value"/> is written with the metadata <see cref="CacheOptions.SerializerOptions"/> supplies
/// for its runtime type and is read back as a <see cref="System.Text.Json.JsonElement"/>; the middleware then reads it as
/// the response type the requesting message declares. <see cref="TypeName"/> is recorded but never used to select a type
/// unless <see cref="CacheOptions.AllowCachedTypeAssemblyScan"/> is enabled.
/// </para>
/// </remarks>
public sealed class CachedValue
{
	/// <summary>
	/// Gets the cached value object.
	/// </summary>
	public object? Value { get; init; }

	/// <summary>
	/// Gets a value indicating whether the value should be cached.
	/// </summary>
	public bool ShouldCache { get; init; }

	/// <summary>
	/// Gets a value indicating whether the handler has been executed.
	/// </summary>
	public bool HasExecuted { get; init; }

	/// <summary>
	/// Gets the assembly-qualified type name for deserialization.
	/// </summary>
	public string? TypeName { get; init; }

	/// <summary>
	/// Gets the version stamp each of this entry's tags had at the moment this entry was written, or
	/// <see langword="null" /> for an entry written before this mechanism existed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// These are write-time stamps, frozen once and never refreshed: an entry is written once and read
	/// many times, so the value baked in here is simply the tag's version at the moment of the write,
	/// which is already known then. A read compares each of these against the tag's <em>current</em>
	/// stamp (fetched fresh from the tracker, never cached alongside the entry) to decide whether the
	/// entry has since been invalidated.
	/// </para>
	/// <para>
	/// A tag with no stamp yet in the tracker's backend (a tag nothing has ever invalidated) and an
	/// entry with no recorded stamp for one of its own tags (typically an entry serialized before this
	/// property existed) are different conditions and must not be treated the same way: the former has
	/// nothing to compare against because nothing has happened to the tag yet, and is safe to treat as
	/// still valid; the latter has nothing to compare against because the entry itself is missing the
	/// information needed to prove validity, and must be treated as invalidated. Read this dictionary
	/// as absent-means-unprovable, not absent-means-valid.
	/// </para>
	/// </remarks>
	public IReadOnlyDictionary<string, string>? TagStamps { get; init; }

	/// <summary>
	/// Gets the identity of the action type that stored this entry, or <see langword="null" /> when it
	/// could not be determined.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A cache key does not commit to the action that produced it. On the <see cref="ICacheable{T}" />
	/// path the key is whatever <c>GetCacheKey()</c> returns, so two different action types can return
	/// the same string and address one entry — <c>$"user:{UserId}"</c> on a name query and an email
	/// query is ordinary code. Where those actions also share a response type, nothing about the stored
	/// value distinguishes them, and the second caller would be served the first's data.
	/// </para>
	/// <para>
	/// Recording the storing action here lets a read attribute the entry and decline one that is not
	/// its own, so the collision costs a cache miss instead of returning another action's value. It is
	/// deliberately not <see cref="System.Type.AssemblyQualifiedName" />: that carries the assembly
	/// version, so a package upgrade would invalidate every stored entry.
	/// </para>
	/// </remarks>
	internal string? ActionTypeName { get; init; }
}
