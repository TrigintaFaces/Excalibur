// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Data.ElasticSearch;
using ElasticSearch_Paging.Domain;

namespace ElasticSearch_Paging.Repositories;

public interface ILogRepository : IElasticRepositoryBase<LogEntry>, IElasticRepositoryBaseQuery<LogEntry>
{
}
