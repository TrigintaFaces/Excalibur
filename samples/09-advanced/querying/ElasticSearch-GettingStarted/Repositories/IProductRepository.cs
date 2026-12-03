// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Data.ElasticSearch;
using ElasticSearch_GettingStarted.Domain;

namespace ElasticSearch_GettingStarted.Repositories;

public interface IProductRepository : IElasticRepositoryBase<Product>, IElasticRepositoryBaseQuery<Product>
{
}
