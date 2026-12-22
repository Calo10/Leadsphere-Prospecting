-- LeadSphere global intelligence layer, migration 001 (core). Additive and idempotent: safe to run any number of times.
-- Target: the LeadSphere database (same server; no new resource). Touches ONLY ls_intel_* tables.
-- Rollback: see rollback-intel.sql
IF OBJECT_ID('dbo.ls_intel_companies') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_companies (
        id uniqueidentifier NOT NULL PRIMARY KEY,
        scope varchar(8) NOT NULL,                       -- 'org' | 'global'
        org_id uniqueidentifier NULL,                    -- owner when scope = 'org'; NULL when 'global'
        domain nvarchar(255) NOT NULL,
        name nvarchar(300) NOT NULL,
        industry nvarchar(200) NULL, location nvarchar(300) NULL, size_hint nvarchar(100) NULL,
        description nvarchar(1000) NULL,
        source_type varchar(40) NOT NULL, source_url nvarchar(1000) NULL,
        first_seen_at datetimeoffset NOT NULL, identity_verified_at datetimeoffset NOT NULL, attributes_verified_at datetimeoffset NOT NULL,
        expires_at datetimeoffset NOT NULL, status varchar(20) NOT NULL DEFAULT 'active', channels_json nvarchar(max) NULL,
        org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED,
        CONSTRAINT CK_ls_intel_companies_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE UNIQUE INDEX UX_ls_intel_companies ON dbo.ls_intel_companies (scope, org_key, domain);
    CREATE INDEX IX_ls_intel_companies_expiry ON dbo.ls_intel_companies (expires_at);
END;
IF OBJECT_ID('dbo.ls_intel_contacts') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_contacts (
        id uniqueidentifier NOT NULL PRIMARY KEY,
        scope varchar(8) NOT NULL, org_id uniqueidentifier NULL, domain nvarchar(255) NOT NULL,
        full_name nvarchar(200) NOT NULL, title nvarchar(300) NULL, department nvarchar(60) NULL, seniority nvarchar(40) NULL, location nvarchar(200) NULL,
        evidence_quote nvarchar(600) NOT NULL, evidence_url nvarchar(1000) NOT NULL, source_type varchar(40) NOT NULL,
        first_seen_at datetimeoffset NOT NULL, verified_at datetimeoffset NOT NULL, expires_at datetimeoffset NOT NULL,
        channels_json nvarchar(max) NULL,
        org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED,
        CONSTRAINT CK_ls_intel_contacts_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE UNIQUE INDEX UX_ls_intel_contacts ON dbo.ls_intel_contacts (scope, org_key, domain, full_name);
END;
IF OBJECT_ID('dbo.ls_intel_signals') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_signals (
        id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(),
        scope varchar(8) NOT NULL, org_id uniqueidentifier NULL, domain nvarchar(255) NOT NULL,
        summary nvarchar(500) NOT NULL, evidence_url nvarchar(1000) NOT NULL, observed_at datetimeoffset NOT NULL, valid_until datetimeoffset NOT NULL,
        CONSTRAINT CK_ls_intel_signals_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE INDEX IX_ls_intel_signals ON dbo.ls_intel_signals (domain, valid_until);
END;
