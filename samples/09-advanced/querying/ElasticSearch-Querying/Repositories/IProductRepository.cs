// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using ElasticSearchQuerying.Domain;

using Excalibur.Data.ElasticSearch;

namespace ElasticSearchQuerying.Repositories;

/// <summary>
/// Repository interface for product search operations.
/// Combines CRUD and query capabilities from the Elasticsearch base interfaces.
/// </summary>
public interface IProductRepository : IElasticRepositoryBase<Product>, IElasticRepositoryBaseQuery<Product>;
