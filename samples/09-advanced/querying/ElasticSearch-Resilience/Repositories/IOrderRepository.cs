// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Data.ElasticSearch;
using ElasticSearch_Resilience.Domain;

namespace ElasticSearch_Resilience.Repositories;

public interface IOrderRepository : IElasticRepositoryBase<Order>, IElasticRepositoryBaseQuery<Order>
{
}
