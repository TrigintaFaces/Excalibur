// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

namespace Excalibur.Data.ElasticSearch;

/// <summary>
/// Fluent builder for configuring Elasticsearch data settings.
/// </summary>
public interface IElasticSearchDataBuilder
{
	/// <summary>Sets a single-node URI.</summary>
	IElasticSearchDataBuilder NodeUri(Uri uri);

	/// <summary>Sets cluster node URIs.</summary>
	IElasticSearchDataBuilder NodeUris(IEnumerable<Uri> uris);

	/// <summary>
	/// Sets the Elastic Cloud ID without credentials. An Elastic Cloud deployment cannot be reached without
	/// credentials, so a builder left in this state is refused when the services are registered: use
	/// <see cref="CloudId(string, AuthorizationHeader)"/>.
	/// </summary>
	IElasticSearchDataBuilder CloudId(string cloudId);

	/// <summary>
	/// Sets the Elastic Cloud ID and the credentials the deployment is reached with. The identifier is not an
	/// address: the client decodes the deployment's address from it.
	/// </summary>
	/// <param name="cloudId"> The Elastic Cloud identifier of the deployment. </param>
	/// <param name="credentials"> The credentials, for example an <c>ApiKey</c> or a <c>BasicAuthentication</c>. </param>
	IElasticSearchDataBuilder CloudId(string cloudId, AuthorizationHeader credentials);

	/// <summary>Sets a pre-configured <see cref="ElasticsearchClient"/> instance.</summary>
	IElasticSearchDataBuilder Client(ElasticsearchClient client);

	/// <summary>Sets a factory that resolves an <see cref="ElasticsearchClient"/> from DI.</summary>
	IElasticSearchDataBuilder ClientFactory(Func<IServiceProvider, ElasticsearchClient> factory);

	/// <summary>Binds options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.</summary>
	IElasticSearchDataBuilder BindConfiguration(string sectionPath);

	/// <summary>Sets an index prefix for all indices managed by this provider.</summary>
	IElasticSearchDataBuilder IndexPrefix(string prefix);
}
