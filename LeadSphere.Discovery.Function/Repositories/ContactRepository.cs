using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;

namespace LeadSphere.Discovery.Function.Repositories;

public interface IContactRepository
{
    Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken cancellationToken);
    Task<bool> ExistsByNameAsync(Guid orgId, Guid? companyId, string fullName, CancellationToken cancellationToken);
    Task<bool> ExistsByLinkedInAsync(Guid orgId, string linkedInUrl, CancellationToken cancellationToken);
    Task<bool> InsertAsync(
        Guid orgId,
        Guid searchId,
        Guid? companyId,
        AiContactData contact,
        EmailValidationResult? emailValidation,
        string? locationHint,
        string? companyLinkedInUrl,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stores an evidence-backed individual (AI Search). A named person with a verified title is a contact even without an email, phone or
    /// LinkedIn profile: missing channels are shown as unavailable, never invented. Returns false for a duplicate.
    /// </summary>
    Task<bool> InsertEvidenceContactAsync(Guid orgId, Guid searchId, Guid companyId, AiContactData contact, EmailValidationResult? emailValidation,
        string? locationHint, CancellationToken cancellationToken);
}

public sealed class ContactRepository : IContactRepository
{
    private readonly ISqlConnectionFactory _connectionFactory;

    public ContactRepository(ISqlConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT COUNT(1)
            FROM ls_contacts
            WHERE org_id = @OrgId AND email = @Email;";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new { OrgId = orgId, Email = email }, cancellationToken: cancellationToken);
        var count = await connection.ExecuteScalarAsync<int>(command);
        return count > 0;
    }

    public async Task<bool> ExistsByNameAsync(Guid orgId, Guid? companyId, string fullName, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT COUNT(1)
            FROM ls_contacts
            WHERE org_id = @OrgId
              AND LTRIM(RTRIM(CONCAT(first_name, ' ', last_name))) = @FullName
              AND ((@CompanyId IS NULL AND company_id IS NULL) OR company_id = @CompanyId);";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new { OrgId = orgId, CompanyId = companyId, FullName = fullName }, cancellationToken: cancellationToken);
        var count = await connection.ExecuteScalarAsync<int>(command);
        return count > 0;
    }

    public async Task<bool> ExistsByLinkedInAsync(Guid orgId, string linkedInUrl, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT COUNT(1)
            FROM ls_contacts
            WHERE org_id = @OrgId AND linkedin_url = @LinkedInUrl;";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new { OrgId = orgId, LinkedInUrl = linkedInUrl }, cancellationToken: cancellationToken);
        var count = await connection.ExecuteScalarAsync<int>(command);
        return count > 0;
    }

    public async Task<bool> InsertAsync(
        Guid orgId,
        Guid searchId,
        Guid? companyId,
        AiContactData contact,
        EmailValidationResult? emailValidation,
        string? locationHint,
        string? companyLinkedInUrl,
        CancellationToken cancellationToken)
    {
        var row = PersistableContactMapper.Map(contact, locationHint, companyLinkedInUrl);
        if (row is null)
            return false;

        const string sql = @"
            INSERT INTO ls_contacts (org_id, company_id, search_id, first_name, last_name, email, phone, job_title, linkedin_url, metadata_json)
            VALUES (@OrgId, @CompanyId, @SearchId, @FirstName, @LastName, @Email, @Phone, @JobTitle, @LinkedInUrl, @MetadataJson);";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new
        {
            OrgId = orgId,
            CompanyId = companyId,
            SearchId = searchId,
            row.FirstName,
            row.LastName,
            row.Email,
            row.Phone,
            row.JobTitle,
            row.LinkedInUrl,
            MetadataJson = MetadataBuilder.ForContact(emailValidation, contact.FitScore, contact.AiSummary)
        }, cancellationToken: cancellationToken);

        await connection.ExecuteAsync(command);
        return true;
    }

    public async Task<bool> InsertEvidenceContactAsync(Guid orgId, Guid searchId, Guid companyId, AiContactData contact,
        EmailValidationResult? emailValidation, string? locationHint, CancellationToken cancellationToken)
    {
        var fullName = ValueNormalizer.Text(contact.FullName);
        if (fullName is null) return false;
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts[0];
        var lastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : null;
        var email = ValueNormalizer.Text(contact.Email)?.ToLowerInvariant();
        var phone = PhoneNormalizer.Normalize(contact.Phone, locationHint);
        var linkedIn = LinkedInContactUrl.NormalizePersonal(contact.LinkedInUrl);

        // One row per person per company/organization (the unique person is the LinkedIn profile, else the email, else the name at that company).
        const string sql = @"
            SET XACT_ABORT ON;
            IF (@LinkedInUrl IS NOT NULL AND EXISTS (SELECT 1 FROM ls_contacts WHERE org_id = @OrgId AND linkedin_url = @LinkedInUrl))
               OR (@Email IS NOT NULL AND EXISTS (SELECT 1 FROM ls_contacts WHERE org_id = @OrgId AND email = @Email))
               OR EXISTS (SELECT 1 FROM ls_contacts WHERE org_id = @OrgId AND company_id = @CompanyId
                          AND LTRIM(RTRIM(CONCAT(first_name, ' ', last_name))) = @FullName)
            BEGIN
                SELECT CAST(0 AS INT);
                RETURN;
            END
            INSERT INTO ls_contacts (org_id, company_id, search_id, first_name, last_name, email, phone, job_title, linkedin_url, metadata_json)
            VALUES (@OrgId, @CompanyId, @SearchId, @FirstName, @LastName, @Email, @Phone, @JobTitle, @LinkedInUrl, @MetadataJson);
            SELECT CAST(1 AS INT);";

        await using var connection = _connectionFactory.CreateConnection();
        var inserted = await connection.ExecuteScalarAsync<int>(new CommandDefinition(sql, new
        {
            OrgId = orgId,
            CompanyId = companyId,
            SearchId = searchId,
            FullName = fullName,
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Phone = phone,
            JobTitle = ValueNormalizer.Text(contact.JobTitle),
            LinkedInUrl = linkedIn,
            MetadataJson = MetadataBuilder.ForContact(emailValidation, contact.FitScore, contact.AiSummary, contact.Provenance)
        }, cancellationToken: cancellationToken));
        return inserted == 1;
    }
}
