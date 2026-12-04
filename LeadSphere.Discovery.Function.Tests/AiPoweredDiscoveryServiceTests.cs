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
    public async Task RunAsync_inserts_companies_and_company_contacts_via_cheap_search()
    {
        var orgId = Guid.NewGuid();
        var searchId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var webSearch = new FakeWebSearchService();
        webSearch.ResultsByQuery["nearshore software company"] =
        [
            new WebSearchResult { Title = "Acme Soft", Url = "https://acme-soft.example/", Snippet = "Nearshore" },
            new WebSearchResult { Title = "Beta Dev", Url = "https://beta-dev.example/", Snippet = "Staff aug" },
            new WebSearchResult { Title = "Gamma Labs", Url = "https://gamma-labs.example/", Snippet = "Outsourcing" },
        ];

        var companies = new FakeCompanyRepository();
        var contacts = new FakeContactRepository();
        var scraper = new FakeWebScraperService();
        var http = new FakeOpenAiHttpClientFactory();

        var service = new AiPoweredDiscoveryService(
            webSearch,
            scraper,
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
                MaxSearchQueries = 3,
                MaxResultsPerSearchQuery = 5,
                MaxWebSearchCallsPerSearch = 10,
                MaxResearchPasses = 2,
                PreferredWebProvider = "Bing"
            }),
            MsOptions.Create(new WebSearchOptions
            {
                Bing = new BingSearchOptions { ApiKey = "bing-key" }
            }),
            NullLogger<AiPoweredDiscoveryService>.Instance);

        var search = new SearchRecord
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
        };

        var message = new DiscoveryJobMessage
        {
            JobId = jobId,
            SearchId = searchId,
            OrgId = orgId,
            IsPretest = false
        };

        var (companiesInserted, contactsInserted) = await service.RunAsync(
            message,
            search,
            new WebSearchContext { CountryCode = "us", Language = "en" },
            "Latin America",
            isPretest: false,
            tryAbort: (_, _, _, _) => Task.FromResult(false),
            CancellationToken.None);

        companiesInserted.Should().BeGreaterThanOrEqualTo(3);
        contactsInserted.Should().BeGreaterThanOrEqualTo(3);
        companies.Inserted.Should().HaveCountGreaterThanOrEqualTo(3);
        contacts.Inserted.Should().HaveCountGreaterThanOrEqualTo(3);
        contacts.Inserted.Should().OnlyContain(c =>
            !string.IsNullOrWhiteSpace(c.Email) || !string.IsNullOrWhiteSpace(c.Phone));
        webSearch.ProviderOverrides.Should().Contain("bing");
        webSearch.ProviderOverrides.Should().NotContain(p =>
            string.Equals(p, "serpapi", StringComparison.OrdinalIgnoreCase));
        // plan + synthesize + at least one expansion plan because inserted < MinCompaniesTarget
        http.RequestCount.Should().BeGreaterThan(4);
        webSearch.Calls.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task RunAsync_fails_when_only_serpapi_is_configured()
    {
        var service = new AiPoweredDiscoveryService(
            new FakeWebSearchService(),
            new FakeWebScraperService(),
            new FakeCompanyRepository(),
            new FakeContactRepository(),
            new FakeOpenAiHttpClientFactory(),
            MsOptions.Create(new OpenAiOptions { Provider = "OpenAI", ApiKey = "k", BaseUrl = "https://openai.test/v1/" }),
            MsOptions.Create(new AIPoweredSearchOptions()),
            MsOptions.Create(new WebSearchOptions
            {
                Provider = "SerpApi",
                SerpApi = new SerpApiOptions { ApiKey = "serp-key" }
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
            .WithMessage("*Bing*Google CSE*SerpAPI is Classic-only*");
    }

    private sealed class FakeWebSearchService : IWebSearchService
    {
        public Dictionary<string, IReadOnlyList<WebSearchResult>> ResultsByQuery { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string?> ProviderOverrides { get; } = [];
        public int Calls { get; private set; }

        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(
            string query,
            int maxResults,
            WebSearchContext? context,
            CancellationToken cancellationToken,
            bool countAgainstBudget = true,
            string? providerOverride = null)
        {
            Calls++;
            ProviderOverrides.Add(providerOverride);
            if (ResultsByQuery.TryGetValue(query, out var exact))
                return Task.FromResult(exact);

            // Match any planned query by returning the first seeded batch.
            var first = ResultsByQuery.Values.FirstOrDefault() ?? [];
            return Task.FromResult(first);
        }
    }

    private sealed class FakeWebScraperService : IWebScraperService
    {
        public Task<CompanyCandidate> ScrapeCompanyAsync(
            WebSearchResult searchResult,
            string? locationHint,
            CancellationToken cancellationToken)
        {
            var domain = new Uri(searchResult.Url).Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(new CompanyCandidate
            {
                Name = searchResult.Title,
                Website = searchResult.Url,
                Domain = domain,
                SourceUrl = searchResult.Url,
                RawText = $"{searchResult.Title} is a nearshore software company. Contact info@{domain} or +1 555 0100. Privacy policy and about us."
            });
        }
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
        private int _requestCount;
        public int RequestCount => _requestCount;

        public HttpClient CreateClient(string name)
        {
            var handler = new StubHandler(() =>
            {
                var n = Interlocked.Increment(ref _requestCount);
                if (n == 1)
                {
                    return JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                message = new
                                {
                                    content = """
                                    {
                                      "segments": ["Nearshore SaaS", "Staff aug"],
                                      "queries": ["nearshore software company"]
                                    }
                                    """
                                }
                            }
                        }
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
                                content = $$"""
                                {
                                  "company": {
                                    "name": "Lead Co {{n}}",
                                    "website": "https://lead-{{n}}.example",
                                    "domain": "lead-{{n}}.example",
                                    "industry": "Software",
                                    "location": "Bogotá, Colombia",
                                    "address": "Calle 1",
                                    "description": "Nearshore software",
                                    "employeeCount": 40
                                  },
                                  "email": "info@lead-{{n}}.example",
                                  "phone": "+1 555 01{{n:00}}",
                                  "buySignal": "Matches ICP",
                                  "sourceUrl": "https://lead-{{n}}.example",
                                  "fitScore": 0.9,
                                  "confidenceScore": 0.8,
                                  "aiSummary": "Nearshore software company"
                                }
                                """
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
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_body(), Encoding.UTF8, "application/json")
                };
                return Task.FromResult(response);
            }
        }
    }
}
