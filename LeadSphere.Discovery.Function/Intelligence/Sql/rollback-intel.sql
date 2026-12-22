-- Rollback of the intelligence layer (DEV/QA only). Drops ONLY ls_intel_* tables; no CRM table (ls_companies, ls_contacts, ls_leads...) or research cache is touched.
-- The application keeps working without them: with the tables gone the store re-creates them on first use, and the layer can be disabled with Intelligence__Enabled=false.
DROP TABLE IF EXISTS dbo.ls_intel_audit;
DROP TABLE IF EXISTS dbo.ls_intel_deletion_requests;
DROP TABLE IF EXISTS dbo.ls_intel_suppressions;
DROP TABLE IF EXISTS dbo.ls_intel_signals;
DROP TABLE IF EXISTS dbo.ls_intel_contacts;
DROP TABLE IF EXISTS dbo.ls_intel_companies;
