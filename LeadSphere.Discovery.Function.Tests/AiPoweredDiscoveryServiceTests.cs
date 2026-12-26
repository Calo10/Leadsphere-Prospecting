using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace LeadSphere.Discovery.Function.Tests;

public class AiPoweredDiscoveryServiceTests
{
    [Fact]
    public async Task RunAsync_inserts_companies_from_model_batches_without_web_search()
    {
        var orgId = Guid.NewGuid();
        var searchId = Guid.NewGuid();
        var companies = new FakeCompanyRepository();
        var contacts = new FakeContactRepository();
        var http = new FakeOpenAiHttpClientFactory(batchSize: 3);

        var service = new AiPoweredDiscoveryService(
            companies,
            contacts,
            http,
            MsOptions.Create(new OpenAiOptions
            {
                Provider = "OpenAI",
                ApiKey = "test-key",
                Model = "gpt-test",
                BaseUrl = "https://openai.test/v1/",
                Deployment = "leadsphere-discovery"
            }),
            MsOptions.Create(new AIPoweredSearchOptions
            {
                MaxCompaniesPerSearch = 500,
                MinCompaniesTarget = 500,
                CompaniesPerBatch = 3,
                MaxResearchBatches = 3
            }),
            NullLogger<AiPoweredDiscoveryService>.Instance);

        var (companiesInserted, contactsInserted) = await service.RunAsync(
            new DiscoveryJobMessage { JobId = Guid.NewGuid(), SearchId = searchId, OrgId = orgId },
            new SearchRecord
            {
                Id = searchId,
                OrgId = orgId,
                Name = "Nearshore",
                ProfileDescription = "Find nearshore software companies in LatAm that build SaaS products for US buyers.",
                CriteriaJson = """{"industry":"Software","location":"Latin America"}""",
                TargetCompanies = true,
                TargetContacts = true,
                SearchMode = "AIPoweredSearch",
                Status = "running"
            },
            new WebSearchContext(),
            "Latin America",
            isPretest: false,
            tryAbort: (_, _, _, _) => Task.FromResult(false),
            CancellationToken.None);

        companiesInserted.Should().BeGreaterThanOrEqualTo(3);
        // Each company's email / phone from research is stored as its contact (original AI Search behaviour).
        contactsInserted.Should().Be(0, "contact data the model states is never stored");
        contacts.Inserted.Should().BeEmpty();
        companies.Inserted.Should().HaveCountGreaterThanOrEqualTo(3);
        http.RequestCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task RunAsync_never_analyzes_more_companies_than_the_plan_depth()
    {
        var orgId = Guid.NewGuid();
        var companies = new FakeCompanyRepository();
        var http = new FakeOpenAiHttpClientFactory(batchSize: 3);
        var service = new AiPoweredDiscoveryService(companies, new FakeContactRepository(), http,
            MsOptions.Create(new OpenAiOptions { Provider = "OpenAI", ApiKey = "k", BaseUrl = "https://openai.test/v1/" }),
            MsOptions.Create(new AIPoweredSearchOptions { MaxCompaniesPerSearch = 500, MinCompaniesTarget = 500, CompaniesPerBatch = 5, MaxResearchBatches = 10 }),
            NullLogger<AiPoweredDiscoveryService>.Instance);

        using var scope = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Begin(orgId, Guid.NewGuid(), "run", null);
        var current = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current!;
        current.MaxCompanies = 10;
        current.AnalyzedCompanies = 4; // analyzed by an earlier delivery of the same job

        await service.RunAsync(
            new DiscoveryJobMessage { JobId = Guid.NewGuid(), SearchId = Guid.NewGuid(), OrgId = orgId },
            new SearchRecord { Id = Guid.NewGuid(), OrgId = orgId, Name = "n", ProfileDescription = "Find nearshore software companies for US buyers now.",
                TargetCompanies = true, SearchMode = "AIPoweredSearch", Status = "running" },
            new WebSearchContext(), null, isPretest: false, tryAbort: (_, _, _, _) => Task.FromResult(false), CancellationToken.None);

        current.AnalyzedCompanies.Should().BeLessThanOrEqualTo(10);
        companies.Inserted.Count.Should().BeLessThanOrEqualTo(6);
    }

    [Fact]
    public async Task RunAsync_fails_when_model_returns_no_companies()
    {
        var http = new FakeOpenAiHttpClientFactory(batchSize: 0);
        var service = new AiPoweredDiscoveryService(
            new FakeCompanyRepository(),
            new FakeContactRepository(),
            http,
            MsOptions.Create(new OpenAiOptions
            {
                Provider = "OpenAI",
                ApiKey = "test-key",
                BaseUrl = "https://openai.test/v1/"
            }),
            MsOptions.Create(new AIPoweredSearchOptions
            {
                MaxCompaniesPerSearch = 50,
                MinCompaniesTarget = 50,
                CompaniesPerBatch = 10,
                MaxResearchBatches = 2
            }),
            NullLogger<AiPoweredDiscoveryService>.Instance);

        var act = () => service.RunAsync(
            new DiscoveryJobMessage { JobId = Guid.NewGuid(), SearchId = Guid.NewGuid(), OrgId = Guid.NewGuid() },
            new SearchRecord
            {
                Id = Guid.NewGuid(),
                OrgId = Guid.NewGuid(),
                Name = "t",
                ProfileDescription = "Find nearshore software companies for US buyers now.",
                TargetCompanies = true,
                SearchMode = "AIPoweredSearch",
                Status = "running"
            },
            new WebSearchContext(),
            null,
            isPretest: false,
            tryAbort: (_, _, _, _) => Task.FromResult(false),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*0 companies*leadsphere-discovery*");
    }

    private sealed class FakeCompanyRepository : ICompanyRepository
    {
        public List<AiCompanyData> Inserted { get; } = [];

        public Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<Guid> InsertAsync(
            Guid orgId,
            Guid searchId,
            AiCompanyData company,
            AiExtractionResult extraction,
            CompanyEnrichmentData enrichment,
            CancellationToken cancellationToken)
        {
            Inserted.Add(company);
            return Task.FromResult(Guid.NewGuid());
        }
    }

    private sealed class FakeContactRepository : IContactRepository
    {
        public List<AiContactData> Inserted { get; } = [];

        public Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> ExistsByNameAsync(Guid orgId, Guid? companyId, string fullName, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> ExistsByLinkedInAsync(Guid orgId, string linkedInUrl, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> InsertEvidenceContactAsync(Guid orgId, Guid searchId, Guid companyId, AiContactData contact, EmailValidationResult? emailValidation,
            string? locationHint, CancellationToken cancellationToken)
        {
            Inserted?.Add(contact);
            return Task.FromResult(true);
        }

        public Task<bool> InsertAsync(
            Guid orgId,
            Guid searchId,
            Guid? companyId,
            AiContactData contact,
            EmailValidationResult? emailValidation,
            string? locationHint,
            string? companyLinkedInUrl,
            CancellationToken cancellationToken)
        {
            Inserted.Add(contact);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeOpenAiHttpClientFactory : IHttpClientFactory
    {
        private readonly int _batchSize;
        private int _requestCount;
        private int _companySeq;
        public int RequestCount => _requestCount;

        public FakeOpenAiHttpClientFactory(int batchSize) => _batchSize = batchSize;

        public HttpClient CreateClient(string name)
        {
            var handler = new StubHandler(() =>
            {
                Interlocked.Increment(ref _requestCount);
                var companies = new List<object>();
                for (var i = 0; i < _batchSize; i++)
                {
                    var n = Interlocked.Increment(ref _companySeq);
                    companies.Add(new
                    {
                        name = $"Lead Co {n}",
                        website = $"https://lead-{n}.example",
                        domain = $"lead-{n}.example",
                        industry = "Software",
                        location = "Bogotá, Colombia",
                        email = $"info@lead-{n}.example",
                        phone = $"+1 555 01{n:00}",
                        buySignal = "Matches ICP",
                        sourceUrl = $"https://lead-{n}.example",
                        fitScore = 0.9,
                        confidenceScore = 0.7,
                        aiSummary = "Nearshore software company"
                    });
                }

                return JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            message = new
                            {
                                content = JsonSerializer.Serialize(new { companies })
                            }
                        }
                    }
                });
            });

            return new HttpClient(handler) { BaseAddress = new Uri("https://openai.test/") };
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly Func<string> _body;
            public StubHandler(Func<string> body) => _body = body;

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_body(), Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
