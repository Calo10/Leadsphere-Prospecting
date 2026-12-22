-- Migration 003: the company search filters an organization's rows by text, so the index it walks covers the searched columns (no per-row key lookups
-- for rows that are not returned). Replaces the narrower index created by 002. Additive and idempotent. Touches ONLY ls_intel_companies indexes.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_companies_search' AND object_id = OBJECT_ID('dbo.ls_intel_companies'))
    CREATE INDEX IX_ls_intel_companies_search ON dbo.ls_intel_companies (scope, org_key, status, expires_at)
        INCLUDE (id, domain, name, industry, location, size_hint, description, identity_verified_at, attributes_verified_at);
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ls_intel_companies_org' AND object_id = OBJECT_ID('dbo.ls_intel_companies'))
    DROP INDEX IX_ls_intel_companies_org ON dbo.ls_intel_companies;
