// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text;
using System.Text.Json;

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;

using Excalibur.Compliance.Azure;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// A one-key Key Vault held in memory and answered over HTTP, reached through the real Azure SDK
/// <see cref="KeyClient"/> by way of <see cref="AzureKeyVaultOptions.KeyClientOptions"/>. No SDK type is
/// faked: the stub sits below the SDK, at <see cref="HttpMessageHandler"/>, so the requests recorded are the
/// ones the SDK really sends and the state it holds is changed only by them.
/// </summary>
internal sealed class StubVault : HttpMessageHandler
{
	public const string VaultUri = "https://unit-tests.invalid/";
	public const string KeyNamePrefix = "dispatch-";
	public const string KeyId = "orders";
	public const string KeyName = KeyNamePrefix + KeyId;

	private int _patchesApplied;

	/// <summary>Gets the key's versions, oldest first. The last one is the current version.</summary>
	public List<StubVersion> Versions { get; } = [];

	/// <summary>
	/// Gets or sets the status a read of a DISABLED version answers with. <see cref="HttpStatusCode.OK"/>
	/// returns it like any other version.
	/// </summary>
	public HttpStatusCode DisabledReadStatus { get; set; } = HttpStatusCode.NotFound;

	/// <summary>Gets or sets a value indicating whether every read of the key is refused as forbidden.</summary>
	public bool ForbidEveryRead { get; set; }

	/// <summary>Gets or sets how many updates succeed before every later one fails with a server error.</summary>
	public int UpdatesBeforeFailure { get; set; } = int.MaxValue;

	/// <summary>Gets the method, path and body of every authenticated request, in order.</summary>
	public List<(string Method, string Path, string Body)> Requests { get; } = [];

	/// <summary>Gets the version ids the vault assigns to the versions it mints next, in order.</summary>
	public Queue<string> MintIds { get; } = [];

	/// <summary>Gets or sets the key type the vault reports for the key.</summary>
	public string KeyType { get; set; } = "RSA";

	/// <summary>Adds a version, a minute newer than the one before unless a creation instant is given.</summary>
	public StubVersion AddVersion(bool enabled = true, string? id = null, long? created = null)
	{
		var version = new StubVersion
		{
			Id = id ?? $"{Versions.Count + 1:x32}",
			Enabled = enabled,
			Created = created ?? 1_700_000_000 + (Versions.Count * 60),
		};

		Versions.Add(version);
		return version;
	}

	/// <summary>
	/// The number a version id maps to, computed here independently of the provider: the low 31 bits of the
	/// SHA-256 of the id's UTF-8 bytes, read big-endian, with zero replaced by one.
	/// </summary>
	public static int NumberOf(string versionId)
	{
		var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(versionId));
		var low = (int)(((uint)hash[28] << 24 | (uint)hash[29] << 16 | (uint)hash[30] << 8 | hash[31]) & 0x7FFF_FFFF);
		return low == 0 ? 1 : low;
	}

	/// <summary>
	/// Finds pairs of DISTINCT version ids that map to the same number. Thirty-one bits is a small space for a
	/// birthday search: a few hundred thousand candidates yield several pairs in well under a second.
	/// </summary>
	public static List<(string First, string Second)> CollidingIdPairs(int count)
	{
		var seen = new Dictionary<int, string>();
		var pairs = new List<(string, string)>();

		for (var i = 0; pairs.Count < count; i++)
		{
			var candidate = $"c{i:x31}";
			if (seen.Remove(NumberOf(candidate), out var earlier))
			{
				pairs.Add((earlier, candidate));
			}
			else
			{
				seen[NumberOf(candidate)] = candidate;
			}
		}

		return pairs;
	}

	public AzureKeyVaultProvider CreateProvider()
	{
		var keyClientOptions = new KeyClientOptions
		{
			DisableChallengeResourceVerification = true,
#pragma warning disable CA2000 // The transport and its client live as long as the provider under test.
			Transport = new HttpClientTransport(new HttpClient(this)),
#pragma warning restore CA2000
		};
		keyClientOptions.Retry.MaxRetries = 0;

		return new AzureKeyVaultProvider(
			Microsoft.Extensions.Options.Options.Create(new AzureKeyVaultOptions
			{
				VaultUri = new Uri(VaultUri),
				KeyNamePrefix = KeyNamePrefix,
				Credential = new FixedTokenCredential(),
				KeyClientOptions = keyClientOptions,
			}),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<AzureKeyVaultProvider>.Instance);
	}

	public static string Kid(string versionId) => $"{VaultUri}keys/{KeyName}/{versionId}";

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		// The SDK sends its first request with no credential and no body, to be told how to authenticate.
		if (request.Headers.Authorization is null)
		{
			var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
			challenge.Headers.TryAddWithoutValidation(
				"WWW-Authenticate",
				"Bearer authorization=\"https://login.microsoftonline.com/unit-tests\", resource=\"https://vault.azure.net\"");
			return challenge;
		}

		var path = request.RequestUri!.AbsolutePath;
		var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
		Requests.Add((request.Method.Method, path, body));

		var segments = path.Trim('/').Split('/');

		if (request.Method == HttpMethod.Get)
		{
			return segments switch
			{
				["keys"] => Json(new { value = Versions.Count == 0 ? [] : new object[] { Item(Versions[^1], versioned: false) } }),
				["keys", _, "versions"] => Versions.Count == 0
					? Refused(HttpStatusCode.NotFound)
					: Json(new { value = Versions.Select(v => Item(v, versioned: true)) }),
				["keys", _] => Read(Versions.Count == 0 ? null : Versions[^1]),
				["keys", _, var id] => Read(Versions.Find(v => v.Id == id)),
				_ => Refused(HttpStatusCode.NotFound),
			};
		}

		if (request.Method == HttpMethod.Post)
		{
			// A create adds a version, also when the key already exists. It is stamped with the same second as
			// the version before it, because that is the hard case: two versions the vault cannot order by time.
			var minted = AddVersion(
				id: MintIds.Count > 0 ? MintIds.Dequeue() : null,
				created: Versions.Count > 0 ? Versions[^1].Created : null);
			if (body.Length > 0)
			{
				Apply(minted, body);
			}

			return Json(Key(minted));
		}

		// PATCH: update one version's attributes and tags.
		if (_patchesApplied >= UpdatesBeforeFailure)
		{
			return Refused(HttpStatusCode.InternalServerError);
		}

		_patchesApplied++;
		var target = Versions.Find(v => v.Id == segments[^1])!;
		Apply(target, body);
		return Json(Key(target));
	}

	private static void Apply(StubVersion version, string body)
	{
		using var document = JsonDocument.Parse(body);

		if (document.RootElement.TryGetProperty("attributes", out var attributes)
			&& attributes.TryGetProperty("enabled", out var enabled))
		{
			version.Enabled = enabled.GetBoolean();
		}

		if (document.RootElement.TryGetProperty("tags", out var tags))
		{
			version.Tags.Clear();
			foreach (var tag in tags.EnumerateObject())
			{
				version.Tags[tag.Name] = tag.Value.GetString()!;
			}
		}
	}

	private HttpResponseMessage Read(StubVersion? version)
	{
		if (ForbidEveryRead)
		{
			return Refused(HttpStatusCode.Forbidden);
		}

		if (version is null)
		{
			return Refused(HttpStatusCode.NotFound);
		}

		return !version.Enabled && DisabledReadStatus != HttpStatusCode.OK
			? Refused(DisabledReadStatus)
			: Json(Key(version));
	}

	private static object Attributes(StubVersion version) =>
		new { enabled = version.Enabled, created = version.Created, updated = version.Created, recoveryLevel = "Recoverable" };

	private static object Item(StubVersion version, bool versioned) => new
	{
		kid = versioned ? Kid(version.Id) : $"{VaultUri}keys/{KeyName}",
		attributes = Attributes(version),
		tags = version.Tags,
	};

	// A 2048-bit modulus, encoded as some vaults encode it: with a leading zero byte, 257 bytes in all. The key
	// size is the size of the number, not of its encoding.
	private static readonly string Modulus = Convert.ToBase64String([0, .. Enumerable.Repeat((byte)0xA5, 256)])
		.TrimEnd('=').Replace('+', '-').Replace('/', '_');

	private object Key(StubVersion version) => new
	{
		key = new { kid = Kid(version.Id), kty = KeyType, n = Modulus, e = "AQAB", key_ops = Array.Empty<string>() },
		attributes = Attributes(version),
		tags = version.Tags,
	};

	private static HttpResponseMessage Json(object payload) =>
		new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

	private static HttpResponseMessage Refused(HttpStatusCode status) =>
		new(status)
		{
			Content = new StringContent(
				"{\"error\":{\"code\":\"Refused\",\"message\":\"The stub vault refused this request.\"}}",
				Encoding.UTF8,
				"application/json"),
		};

	internal sealed class StubVersion
	{
		public required string Id { get; init; }

		public bool Enabled { get; set; }

		public long Created { get; init; }

		public Dictionary<string, string> Tags { get; } = [];

		public int Number => NumberOf(Id);
	}

	private sealed class FixedTokenCredential : TokenCredential
	{
		private static AccessToken Token => new("unit-test-token", DateTimeOffset.UtcNow.AddHours(1));

		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			new(Token);
	}
}
