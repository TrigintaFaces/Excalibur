// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;

namespace Excalibur.Outbox.ElasticSearch;

internal sealed class ElasticSearchOutboxBuilder : IElasticSearchOutboxBuilder
{
	private readonly ElasticsearchOutboxOptions _options;

	internal ElasticSearchOutboxBuilder(ElasticsearchOutboxOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	internal Uri? NodeUriValue { get; private set; }
	internal IEnumerable<Uri>? NodeUrisValue { get; private set; }
	internal string? CloudIdValue { get; private set; }
	internal ElasticsearchClient? ClientInstance { get; private set; }
	internal Func<IServiceProvider, ElasticsearchClient>? ClientFactoryFunc { get; private set; }
	internal IJsonTypeInfoResolver? SourceTypeInfoResolver { get; private set; }
	internal string? BindConfigurationPath { get; private set; }

	// Null until the caller names an index, so the registration can tell "not set here" from the default.
	internal string? IndexNameValue { get; private set; }

	public IElasticSearchOutboxBuilder NodeUri(Uri uri)
	{
		ArgumentNullException.ThrowIfNull(uri);
		NodeUriValue = uri;
		NodeUrisValue = null;
		CloudIdValue = null;
		ClientInstance = null;
		ClientFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	public IElasticSearchOutboxBuilder NodeUris(IEnumerable<Uri> uris)
	{
		ArgumentNullException.ThrowIfNull(uris);
		NodeUrisValue = uris;
		NodeUriValue = null;
		CloudIdValue = null;
		ClientInstance = null;
		ClientFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	public IElasticSearchOutboxBuilder CloudId(string cloudId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(cloudId);
		CloudIdValue = cloudId;
		NodeUriValue = null;
		NodeUrisValue = null;
		ClientInstance = null;
		ClientFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	public IElasticSearchOutboxBuilder Client(ElasticsearchClient client)
	{
		ArgumentNullException.ThrowIfNull(client);
		ClientInstance = client;
		NodeUriValue = null;
		NodeUrisValue = null;
		CloudIdValue = null;
		ClientFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	public IElasticSearchOutboxBuilder ClientFactory(Func<IServiceProvider, ElasticsearchClient> factory)
	{
		ArgumentNullException.ThrowIfNull(factory);
		ClientFactoryFunc = factory;
		NodeUriValue = null;
		NodeUrisValue = null;
		CloudIdValue = null;
		ClientInstance = null;
		BindConfigurationPath = null;
		return this;
	}

	public IElasticSearchOutboxBuilder BindConfiguration(string sectionPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
		BindConfigurationPath = sectionPath;
		NodeUriValue = null;
		NodeUrisValue = null;
		CloudIdValue = null;
		ClientInstance = null;
		ClientFactoryFunc = null;
		return this;
	}

    public IElasticSearchOutboxBuilder SourceSerializer(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        SourceTypeInfoResolver = resolver;
        return this;
    }

	public IElasticSearchOutboxBuilder IndexName(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		_options.IndexName = name;
		IndexNameValue = name;
		return this;
	}
}
