-- LeadSphere global intelligence layer, migration 002: retention, deletion requests, suppressions, audit, indexes, domain integrity.
-- Additive and idempotent. Requires 001. Touches ONLY ls_intel_* tables.
IF OBJECT_ID('dbo.ls_intel_suppressions') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_suppressions (
        id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(),
        org_id uniqueidentifier NULL,                        -- NULL = applies to every organization (erasure / opt-out)
        domain nvarchar(255) NOT NULL,
        contact_key varchar(16) NOT NULL DEFAULT '',         -- '' = the whole company; otherwise sha256(name) prefix: the name itself is not kept
        reason varchar(40) NOT NULL,
        request_id uniqueidentifier NULL,
        created_at datetimeoffset NOT NULL,
        org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED);
    CREATE UNIQUE INDEX UX_ls_intel_suppressions ON dbo.ls_intel_suppressions (org_key, domain, contact_key);
    CREATE INDEX IX_ls_intel_suppressions_domain ON dbo.ls_intel_suppressions (domain);
END;
IF OBJECT_ID('dbo.ls_intel_deletion_requests') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_deletion_requests (
        id uniqueidentifier NOT NULL PRIMARY KEY,
        kind varchar(20) NOT NULL,                           -- organization | company | contact
        org_id uniqueidentifier NULL,
        domain nvarchar(255) NULL,
        contact_name nvarchar(200) NULL,                     -- cleared when the request completes
        suppress bit NOT NULL DEFAULT 0,
        reason varchar(40) NOT NULL,
        requested_at datetimeoffset NOT NULL,
        status varchar(12) NOT NULL DEFAULT 'pending',       -- pending | processing | done
        claimed_at datetimeoffset NULL,
        completed_at datetimeoffset NULL,
        CONSTRAINT CK_ls_intel_deletion_requests_kind CHECK (kind IN ('organization','company','contact')));
    CREATE INDEX IX_ls_intel_deletion_requests_status ON dbo.ls_intel_deletion_requests (status, requested_at);
END;
IF OBJECT_ID('dbo.ls_intel_audit') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_audit (
        id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        at datetimeoffset NOT NULL,
        action varchar(40) NOT NULL,
        request_id uniqueidentifier NULL,
        org_id uniqueidentifier NULL,
        kind varchar(20) NULL,
        domain nvarchar(255) NULL,
        contact_hash varchar(16) NULL,
        companies int NOT NULL DEFAULT 0, contacts int NOT NULL DEFAULT 0, signals int NOT NULL DEFAULT 0, cache_rows int NOT NULL DEFAULT 0,
        details nvarchar(500) NULL);
    CREATE INDEX IX_ls_intel_audit_at ON dbo.ls_intel_audit (at);
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_companies_org' AND object_id = OBJECT_ID('dbo.ls_intel_companies'))
    CREATE INDEX IX_ls_intel_companies_org ON dbo.ls_intel_companies (scope, org_key, status, expires_at) INCLUDE (domain, identity_verified_at);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_contacts_domain' AND object_id = OBJECT_ID('dbo.ls_intel_contacts'))
    CREATE INDEX IX_ls_intel_contacts_domain ON dbo.ls_intel_contacts (domain, scope, org_key) INCLUDE (expires_at);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_contacts_expiry' AND object_id = OBJECT_ID('dbo.ls_intel_contacts'))
    CREATE INDEX IX_ls_intel_contacts_expiry ON dbo.ls_intel_contacts (expires_at);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_signals_expiry' AND object_id = OBJECT_ID('dbo.ls_intel_signals'))
    CREATE INDEX IX_ls_intel_signals_expiry ON dbo.ls_intel_signals (valid_until);
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_ls_intel_companies_domain')
    ALTER TABLE dbo.ls_intel_companies WITH CHECK ADD CONSTRAINT CK_ls_intel_companies_domain
        CHECK (domain COLLATE Latin1_General_BIN2 = LOWER(domain) COLLATE Latin1_General_BIN2 AND domain NOT LIKE '%[/:@ ]%' AND domain NOT LIKE 'www.%');
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_ls_intel_contacts_domain')
    ALTER TABLE dbo.ls_intel_contacts WITH CHECK ADD CONSTRAINT CK_ls_intel_contacts_domain
        CHECK (domain COLLATE Latin1_General_BIN2 = LOWER(domain) COLLATE Latin1_General_BIN2 AND domain NOT LIKE '%[/:@ ]%' AND domain NOT LIKE 'www.%');
