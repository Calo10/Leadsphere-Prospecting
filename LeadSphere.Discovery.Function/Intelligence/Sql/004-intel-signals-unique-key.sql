-- Migration 004: a signal is unique per (scope, owner, domain, summary). A unique key lets the upsert be a single serialized MERGE instead of
-- delete+insert, which deadlocked under concurrent searches. Existing duplicates are collapsed (latest observation kept) before the key is created.
-- Additive and idempotent. Touches ONLY ls_intel_signals.
IF COL_LENGTH('dbo.ls_intel_signals', 'summary_hash') IS NULL
    ALTER TABLE dbo.ls_intel_signals ADD summary_hash AS CAST(HASHBYTES('SHA2_256', summary) AS binary(32)) PERSISTED;
IF COL_LENGTH('dbo.ls_intel_signals', 'org_key') IS NULL
    ALTER TABLE dbo.ls_intel_signals ADD org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ls_intel_signals' AND object_id = OBJECT_ID('dbo.ls_intel_signals'))
BEGIN
    EXEC('WITH d AS (SELECT ROW_NUMBER() OVER (PARTITION BY scope, org_key, domain, summary_hash ORDER BY observed_at DESC, id) AS rn FROM dbo.ls_intel_signals) DELETE FROM d WHERE rn > 1;');
    EXEC('CREATE UNIQUE INDEX UX_ls_intel_signals ON dbo.ls_intel_signals (scope, org_key, domain, summary_hash);');
END;
