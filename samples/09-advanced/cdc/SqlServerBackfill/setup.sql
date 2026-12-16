-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: Apache-2.0
-- Apply explicitly to your dedicated sample database before running the program.
IF OBJECT_ID(N'dbo.CustomerBackfill', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerBackfill
    (
        TenantId uniqueidentifier NOT NULL,
        CustomerId bigint NOT NULL,
        DisplayName nvarchar(80) NULL,
        IsDeleted bit NOT NULL,
        CONSTRAINT PK_CustomerBackfill PRIMARY KEY (TenantId, CustomerId)
    );
END;
