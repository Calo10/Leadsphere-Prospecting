using System.Net;
using System.Text;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace LeadSphere.Discovery.Function.Tests;

public class ContactEvidenceVerifierTests
{
    private const string Team = """
        Our Leadership
        Jane Doe
        Chief Technology Officer
        jane.doe@acme.com
        +1 (415) 555-0100
        John Smith
        VP of Sales
        Contact us: info@acme.com or call +1 212 555 0199
        José Pérez
        Director de Tecnología
        """;

    private static CompanyEvidence Evidence(string text = Team, string? linkedIn = null)
    {
        var e = new CompanyEvidence { Domain = "acme.com" };
        e.Pages.Add(new EvidencePage("https://acme.com/team", text));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[\w.]+@[\w.]+\.\w+")) e.Emails.Add(m.Value.ToLowerInvariant());
        e.Phones["14155550100"] = "+1 (415) 555-0100";
        e.Phones["12125550199"] = "+1 212 555 0199";
        if (linkedIn is not null) e.LinkedIn.Add(new PersonLink(linkedIn, "Jane Doe"));
        return e;
    }

    private static ProposedContact Jane(Action<ProposedContact>? tweak = null)
    {
        var p = new ProposedContact { FullName = "Jane Doe", JobTitle = "Chief Technology Officer", EvidenceQuote = "Jane Doe Chief Technology Officer", Email = "jane.doe@acme.com", Phone = "+1 (415) 555-0100" };
        tweak?.Invoke(p);
        return p;
    }

    [Fact]
    public void A_person_named_with_title_on_the_page_is_verified_with_the_data_the_page_supports()
    {
        var v = ContactEvidenceVerifier.Verify(Jane(), Evidence());
        v.Should().NotBeNull();
        v!.FullName.Should().Be("Jane Doe");
        v.Email.Should().Be("jane.doe@acme.com");
        v.Phone.Should().NotBeNull();
        v.Evidence.Should().Contain("Jane Doe").And.Contain("Chief Technology Officer");
        v.SourceUrl.Should().Be("https://acme.com/team");
    }

    [Fact]
    public void A_name_that_is_not_in_the_text_is_never_accepted()
        => ContactEvidenceVerifier.Verify(Jane(p => p.FullName = "Maria Garcia"), Evidence()).Should().BeNull();

    [Fact]
    public void A_title_the_page_does_not_show_next_to_the_name_is_rejected()
        => ContactEvidenceVerifier.Verify(Jane(p => p.JobTitle = "Chief Financial Officer"), Evidence()).Should().BeNull();

    [Fact]
    public void Single_word_names_and_non_person_names_are_rejected()
    {
        ContactEvidenceVerifier.Verify(Jane(p => p.FullName = "Jane"), Evidence()).Should().BeNull();
        ContactEvidenceVerifier.Verify(new ProposedContact { FullName = "Leadership Team", JobTitle = "Our Leadership" }, Evidence()).Should().BeNull();
    }

    [Fact]
    public void An_email_the_site_does_not_publish_is_dropped_but_the_person_stays()
    {
        var v = ContactEvidenceVerifier.Verify(Jane(p => p.Email = "jane@acme.com"), Evidence());
        v.Should().NotBeNull();
        v!.Email.Should().BeNull();
    }

    [Fact]
    public void Another_persons_email_or_a_generic_inbox_is_never_attached()
    {
        var text = Team + "\nSupport\nsarah.lee@acme.com";
        ContactEvidenceVerifier.Verify(Jane(p => p.Email = "sarah.lee@acme.com"), Evidence(text))!.Email.Should().BeNull();
        ContactEvidenceVerifier.Verify(Jane(p => p.Email = "info@acme.com"), Evidence())!.Email.Should().BeNull();
    }

    [Fact]
    public void An_email_pattern_guess_is_never_accepted()
    {
        var v = ContactEvidenceVerifier.Verify(new ProposedContact { FullName = "John Smith", JobTitle = "VP of Sales", Email = "john.smith@acme.com" }, Evidence());
        v.Should().NotBeNull();
        v!.Email.Should().BeNull("john.smith@acme.com is not published anywhere");
    }

    [Fact]
    public void A_company_switchboard_is_not_a_personal_phone()
    {
        var v = ContactEvidenceVerifier.Verify(new ProposedContact { FullName = "John Smith", JobTitle = "VP of Sales", Phone = "+1 212 555 0199" }, Evidence());
        v.Should().NotBeNull();
        v!.Phone.Should().BeNull("the number is printed under 'Contact us', not next to John Smith");
        ContactEvidenceVerifier.Verify(Jane(), Evidence())!.Phone.Should().NotBeNull("it is printed right next to Jane Doe");
    }

    [Fact]
    public void LinkedIn_needs_a_profile_the_site_links_to_and_that_matches_the_name()
    {
        var url = "https://www.linkedin.com/in/jane-doe-123";
        ContactEvidenceVerifier.Verify(Jane(p => p.LinkedInUrl = url), Evidence(linkedIn: url))!.LinkedInUrl.Should().NotBeNull();
        ContactEvidenceVerifier.Verify(Jane(p => p.LinkedInUrl = url), Evidence())!.LinkedInUrl.Should().BeNull("the site does not link it");
        ContactEvidenceVerifier.Verify(Jane(p => p.LinkedInUrl = "https://www.linkedin.com/in/someone-else"), Evidence(linkedIn: url))!.LinkedInUrl.Should().BeNull();
    }

    [Fact]
    public void Accents_do_not_break_matching()
        => ContactEvidenceVerifier.Verify(new ProposedContact { FullName = "Jose Perez", JobTitle = "Director de Tecnologia" }, Evidence()).Should().NotBeNull();

    [Fact]
    public void Empty_evidence_never_yields_contacts()
        => ContactEvidenceVerifier.Verify(Jane(), new CompanyEvidence { Domain = "acme.com" }).Should().BeNull();
}

public class ContactFitScorerTests
{
    private const string Icp = "IT outsourcing and software development companies that need nearshore engineering teams";

    [Fact]
    public void A_cto_at_a_strong_company_scores_high_and_has_a_readable_reason()
    {
        var r = ContactFitScorer.Score("Chief Technology Officer", RoleProfile.Default(Icp), 0.9, companyHasBuySignal: true);
        r.Score.Should().BeGreaterThanOrEqualTo(90);
        r.Seniority.Should().Be(ContactSeniority.Executive);
        r.Department.Should().Be("engineering");
        r.Reason.Should().Contain("target role").And.Contain("company fit 90%");
    }

    [Fact]
    public void Role_relevance_drives_the_score_not_just_seniority()
    {
        var profile = RoleProfile.Default(Icp);
        var cto = ContactFitScorer.Score("Chief Technology Officer", profile, 0.8, false).Score;
        var vpEng = ContactFitScorer.Score("VP of Engineering", profile, 0.8, false).Score;
        var cmo = ContactFitScorer.Score("Chief Marketing Officer", profile, 0.8, false).Score;
        var intern = ContactFitScorer.Score("Marketing Intern", profile, 0.8, false).Score;
        cto.Should().BeGreaterThan(cmo);
        vpEng.Should().BeGreaterThan(cmo);
        cmo.Should().BeGreaterThan(intern);
    }

    [Fact]
    public void The_company_fit_is_a_separate_input_and_scores_stay_within_0_to_100()
    {
        var profile = RoleProfile.Default(Icp);
        var strong = ContactFitScorer.Score("CTO", profile, 1.0, true).Score;
        var weak = ContactFitScorer.Score("CTO", profile, 0.1, false).Score;
        strong.Should().BeInRange(0, 100);
        weak.Should().BeInRange(0, 100);
        strong.Should().BeGreaterThan(weak);
    }

    [Theory]
    [InlineData("Director de Tecnología", ContactSeniority.Director, "engineering")]
    [InlineData("Gerente de Ventas", ContactSeniority.Manager, "sales")]
    [InlineData("Fundador y CEO", ContactSeniority.Executive, "executive")]
    [InlineData("Software Engineer", ContactSeniority.Individual, "engineering")]
    [InlineData("Head of Procurement", ContactSeniority.Director, "procurement")]
    public void Titles_are_classified_in_english_and_spanish(string title, ContactSeniority seniority, string department)
    {
        ContactFitScorer.SeniorityOf(title).Should().Be(seniority);
        ContactFitScorer.DepartmentOf(title).Should().Be(department);
    }

    [Fact]
    public void Default_profile_follows_the_icp()
    {
        RoleProfile.Default("marketing agencies that run paid social campaigns").Departments.Should().Contain("marketing").And.NotContain("engineering");
        RoleProfile.Default(Icp).Departments.Should().Contain(["engineering", "procurement", "executive"]);
    }
}

public class PublicHostGuardTests
{
    [Theory]
    [InlineData("acme.com", true)]
    [InlineData("www.sub.example.co.uk", true)]
    [InlineData("localhost", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("intranet", false)]
    [InlineData("db.internal", false)]
    [InlineData("exa mple.com", false)]
    [InlineData("", false)]
    public void Only_plain_public_dns_names_are_fetched(string host, bool expected)
        => PublicHostGuard.LooksLikePublicHostName(host).Should().Be(expected);

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    public void Addresses_are_checked_at_connect_time(string ip, bool expected)
        => PublicHostGuard.IsPublicAddress(IPAddress.Parse(ip)).Should().Be(expected);
}

public class AiContactDiscoveryServiceTests
{
    private const string Team = "Leadership\nJane Doe\nChief Technology Officer\njane.doe@acme.com\nContact: info@acme.com +1 212 555 0199\nJohn Smith\nVP of Sales\n";

    private sealed class Collector : IContactEvidenceCollector
    {
        public int Calls;
        public Task<CompanyEvidence> CollectAsync(string domain, CancellationToken ct)
        {
            Calls++;
            var e = new CompanyEvidence { Domain = domain, Blocked = !PublicHostGuard.LooksLikePublicHostName(domain) };
            if (domain == "acme.com")
            {
                e.Pages.Add(new EvidencePage("https://acme.com/team", Team));
                e.Emails.Add("jane.doe@acme.com");
                e.Emails.Add("info@acme.com");
                e.Phones["12125550199"] = "+1 212 555 0199";
            }
            return Task.FromResult(e);
        }
    }

    private sealed class Companies : ICompanyRepository
    {
        public Dictionary<Guid, (string Discovery, string? Channels)> Marked { get; } = new();
        public Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken ct) => Task.FromResult(false);
        public Task<Guid> InsertAsync(Guid orgId, Guid searchId, AiCompanyData c, AiExtractionResult x, CompanyEnrichmentData e, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
        public Task MarkContactDiscoveryAsync(Guid orgId, Guid companyId, string discoveryJson, string? channelsJson, CancellationToken ct)
        {
            Marked[companyId] = (discoveryJson, channelsJson);
            return Task.CompletedTask;
        }
    }

    private sealed class Contacts : IContactRepository
    {
        public List<AiContactData> Stored { get; } = [];
        public Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ExistsByNameAsync(Guid orgId, Guid? companyId, string fullName, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ExistsByLinkedInAsync(Guid orgId, string linkedInUrl, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> InsertAsync(Guid orgId, Guid searchId, Guid? companyId, AiContactData contact, EmailValidationResult? v, string? loc, string? li, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> InsertEvidenceContactAsync(Guid orgId, Guid searchId, Guid companyId, AiContactData contact, EmailValidationResult? v, string? loc, CancellationToken ct)
        {
            if (Stored.Any(c => c.FullName == contact.FullName)) return Task.FromResult(false);
            Stored.Add(contact);
            return Task.FromResult(true);
        }
    }

    private sealed class Emails : IEmailValidationService
    {
        public Task<EmailValidationResult> ValidateAsync(string email, CancellationToken ct) => Task.FromResult(new EmailValidationResult { Email = email, IsValidFormat = true, HasMxRecord = true, Status = "valid" });
        public Task<IReadOnlyList<EmailValidationResult>> ValidateManyAsync(IEnumerable<string> emails, CancellationToken ct) => Task.FromResult<IReadOnlyList<EmailValidationResult>>([]);
    }

    private sealed class Handler(Func<string> body) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body(), Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Meter(Func<Task<(int, string)>>? hook = null) : IDiscoveryAiMeter
    {
        public int Calls;
        public List<string> Operations { get; } = [];
        public async Task<(int Status, string Body)> InvokeAsync(string operation, string deployment, string systemPrompt, string userPrompt, int maxOutputTokens,
            Func<CancellationToken, Task<(int Status, string Body)>> send, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            lock (Operations) Operations.Add(operation);
            return hook is null ? await send(ct) : await hook();
        }
    }

    private static string Completion(string contentJson) =>
        System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = contentJson } } }, usage = new { prompt_tokens = 100, completion_tokens = 50 } });

    private static (AiContactDiscoveryService Service, Companies Companies, Contacts Contacts, Meter Meter, Collector Collector) Build(string modelJson, Meter? meter = null)
    {
        var companies = new Companies();
        var contacts = new Contacts();
        var collector = new Collector();
        meter ??= new Meter();
        var service = new AiContactDiscoveryService(collector, companies, contacts, new Emails(), new Factory(new Handler(() => Completion(modelJson))),
            MsOptions.Create(new OpenAiOptions { Provider = "OpenAI", ApiKey = "k", BaseUrl = "https://openai.test/v1/" }),
            MsOptions.Create(new AIPoweredSearchOptions { ContactDiscoveryConcurrency = 2 }),
            NullLogger<AiContactDiscoveryService>.Instance, meter);
        return (service, companies, contacts, meter, collector);
    }

    private static readonly SearchRecord Search = new() { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Name = "x", ProfileDescription = "IT outsourcing and software development companies" };
    private static readonly DiscoveryJobMessage Message = new() { JobId = Guid.NewGuid(), SearchId = Search.Id, OrgId = Search.OrgId };

    private const string Model = """
        {"contacts":[
          {"fullName":"Jane Doe","jobTitle":"Chief Technology Officer","email":"jane.doe@acme.com","phone":null,"linkedInUrl":null,"evidenceQuote":"Jane Doe Chief Technology Officer"},
          {"fullName":"Maria Garcia","jobTitle":"CEO","email":"maria@acme.com","evidenceQuote":"Maria Garcia CEO"},
          {"fullName":"John Smith","jobTitle":"VP of Sales","email":"john.smith@acme.com","evidenceQuote":"John Smith VP of Sales"}
        ]}
        """;

    [Fact]
    public async Task Only_people_the_site_supports_are_stored_with_evidence_and_a_separate_fit_score()
    {
        var (service, companies, contacts, _, _) = Build(Model);
        var target = new ContactTarget(Guid.NewGuid(), "Acme", "acme.com", 0.9, "Hiring engineers", null, "hello@acme.com", null);
        var stages = new List<string>();

        var result = await service.DiscoverAsync(Message, Search, [target], RoleProfile.Default(Search.ProfileDescription), "US",
            s => { stages.Add(s); return Task.CompletedTask; }, () => Task.FromResult(false), CancellationToken.None);

        result.ContactsInserted.Should().Be(2, "Maria Garcia is not on the site");
        contacts.Stored.Select(c => c.FullName).Should().BeEquivalentTo("Jane Doe", "John Smith");
        var jane = contacts.Stored.Single(c => c.FullName == "Jane Doe");
        jane.Email.Should().Be("jane.doe@acme.com");
        jane.Provenance!.EmailStatus.Should().Be("published");
        jane.Provenance.Evidence.Should().Contain("Chief Technology Officer");
        jane.Provenance.FitScore100.Should().BeGreaterThanOrEqualTo(85);
        jane.FitScore.Should().BeApproximately(jane.Provenance.FitScore100 / 100.0, 0.011);
        var john = contacts.Stored.Single(c => c.FullName == "John Smith");
        john.Email.Should().BeNull("john.smith@acme.com is not published: it is never stored as the contact's email");
        john.Provenance!.EmailStatus.Should().Be("inferred", "the company publishes jane's address, which supports a labelled first.last inference");
        john.Provenance.InferredEmail.Should().Be("john.smith@acme.com");
        john.Provenance.EmailPatternExample.Should().Be(jane.Email);
        john.Provenance.FitScore100.Should().BeLessThan(jane.Provenance.FitScore100);
        stages.Should().ContainInOrder(JobStages.FindingDecisionMakers, JobStages.CalculatingFit, JobStages.EnrichingContacts);

        var (discovery, channels) = companies.Marked.Values.Single();
        discovery.Should().Contain("\"status\":\"found\"");
        channels.Should().Contain("info@acme.com").And.Contain("\"published\"").And.Contain("hello@acme.com").And.Contain("\"unverified\"");
    }

    [Fact]
    public async Task A_company_with_no_reachable_site_is_recorded_without_inventing_contacts()
    {
        var (service, companies, contacts, meter, _) = Build(Model);
        var target = new ContactTarget(Guid.NewGuid(), "Ghost", "ghost-company.com", 0.8, null, null, null, null);

        var result = await service.DiscoverAsync(Message, Search, [target], RoleProfile.Default(Search.ProfileDescription), null,
            _ => Task.CompletedTask, () => Task.FromResult(false), CancellationToken.None);

        result.ContactsInserted.Should().Be(0);
        contacts.Stored.Should().BeEmpty();
        companies.Marked.Values.Single().Discovery.Should().Contain("no_public_pages");
        meter.Calls.Should().Be(0, "no model tokens are spent without page text");
    }

    [Fact]
    public async Task Unsafe_hosts_are_never_fetched()
    {
        var (service, companies, _, meter, _) = Build(Model);
        var target = new ContactTarget(Guid.NewGuid(), "Internal", "169.254.169.254", 0.9, null, null, null, null);
        await service.DiscoverAsync(Message, Search, [target], RoleProfile.Default(null), null, _ => Task.CompletedTask, () => Task.FromResult(false), CancellationToken.None);
        meter.Calls.Should().Be(0, "no tokens are spent on a refused host");
        companies.Marked.Values.Single().Discovery.Should().Contain("unsafe_host");
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("localhost")]
    [InlineData("10.0.0.7")]
    [InlineData("metadata.internal")]
    public async Task The_real_collector_refuses_internal_hosts_without_any_request(string host)
    {
        var collector = new ContactEvidenceCollector(new ThrowingFactory(), MsOptions.Create(new AIPoweredSearchOptions()), NullLogger<ContactEvidenceCollector>.Instance);
        var evidence = await collector.CollectAsync(host, CancellationToken.None);
        evidence.Blocked.Should().BeTrue();
        evidence.IsEmpty.Should().BeTrue();
    }

    private sealed class ThrowingFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No HTTP request may be made for a refused host.");
    }

    [Fact]
    public async Task A_billing_refusal_stops_the_stage_keeps_companies_pending_and_stores_nothing_unpaid()
    {
        var meter = new Meter(() => throw new BillingDeniedException(new BillingDenial("ai_tokens_exhausted", "limit", "leadsphere", "ai.tokens.monthly", null, null, null, null, false, null, null)));
        var (service, companies, contacts, _, _) = Build(Model, meter);
        var targets = Enumerable.Range(0, 3).Select(_ => new ContactTarget(Guid.NewGuid(), "Acme", "acme.com", 0.9, null, null, null, null)).ToList();

        var result = await service.DiscoverAsync(Message, Search, targets, RoleProfile.Default(null), null, _ => Task.CompletedTask, () => Task.FromResult(false), CancellationToken.None);

        result.Denied.Should().BeTrue();
        result.ContactsInserted.Should().Be(0);
        contacts.Stored.Should().BeEmpty();
        companies.Marked.Should().BeEmpty("a refused company has no verdict and is retried later (or reported as partial)");
        result.StillPending.Should().Be(3);
    }

    [Fact]
    public async Task Each_company_costs_exactly_one_metered_model_call_under_the_contacts_operation()
    {
        var (service, _, _, meter, _) = Build(Model);
        var targets = new[] { "acme.com", "acme.com" }.Select(d => new ContactTarget(Guid.NewGuid(), "Acme", d, 0.9, null, null, null, null)).ToList();
        await service.DiscoverAsync(Message, Search, targets, RoleProfile.Default(null), null, _ => Task.CompletedTask, () => Task.FromResult(false), CancellationToken.None);
        meter.Calls.Should().Be(2);
        meter.Operations.Should().OnlyContain(o => o == "ai_contacts");
    }

    [Fact]
    public async Task Role_profile_comes_from_the_model_and_falls_back_to_the_default_when_unusable()
    {
        var (good, _, _, _, _) = Build("""{"roles":[{"label":"Head of Platform","keywords":["head of platform"],"weight":95},{"label":"CIO","keywords":["cio"],"weight":100}],"departments":["engineering"]}""");
        var profile = await good.BuildRoleProfileAsync(Search, CancellationToken.None);
        profile.Roles.Select(r => r.Label).Should().Contain("Head of Platform").And.Contain("CEO / Founder / Owner");
        profile.Departments.Should().Contain("executive");

        var (bad, _, _, _, _) = Build("not json");
        (await bad.BuildRoleProfileAsync(Search, CancellationToken.None)).Departments.Should().Contain("engineering");
    }

    [Fact]
    public void Model_output_parsing_tolerates_code_fences_and_empty_lists()
    {
        AiContactDiscoveryService.Parse("```json\n{\"contacts\":[{\"fullName\":\"A B\",\"jobTitle\":\"CEO\"}]}\n```").Should().ContainSingle();
        AiContactDiscoveryService.Parse("{\"contacts\":[]}").Should().BeEmpty();
        AiContactDiscoveryService.Parse("garbage").Should().BeEmpty();
    }
}

public class RobotsRulesTests
{
    [Fact]
    public void Our_agent_group_wins_and_longest_match_decides()
    {
        var r = RobotsRules.Parse("User-agent: *\nDisallow: /\n\nUser-agent: LeadSphereDiscoveryBot\nDisallow: /private\nAllow: /private/team\n", "leadspherediscoverybot");
        r.IsAllowed("/").Should().BeTrue();
        r.IsAllowed("/team").Should().BeTrue();
        r.IsAllowed("/private/x").Should().BeFalse();
        r.IsAllowed("/private/team").Should().BeTrue();
    }

    [Fact]
    public void A_wildcard_disallow_all_blocks_everything_and_empty_means_allow()
    {
        RobotsRules.Parse("User-agent: *\nDisallow: /\n", "leadspherediscoverybot").IsAllowed("/team").Should().BeFalse();
        RobotsRules.Parse("User-agent: *\nDisallow:\n", "leadspherediscoverybot").IsAllowed("/team").Should().BeTrue();
        RobotsRules.AllowAll.IsAllowed("/anything").Should().BeTrue();
    }
}
