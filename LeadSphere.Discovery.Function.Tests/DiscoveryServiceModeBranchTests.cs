using FluentAssertions;
using LeadSphere.Discovery.Function.Constants;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace LeadSphere.Discovery.Function.Tests;

public class DiscoveryServiceModeBranchTests
{
    [Fact]
    public async Task ProcessJobAsync_routes_ai_powered_mode_to_ai_service()
    {
        var harness = Harness.Create(SearchModes.AIPoweredSearch);
        await harness.Service.ProcessJobAsync(harness.Message, CancellationToken.None);

        harness.AiPowered.Calls.Should().Be(1);
        harness.WebSearch.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ProcessJobAsync_keeps_classic_path_when_mode_is_classic_or_missing()
    {
        var harness = Harness.Create(null);
        await harness.Service.ProcessJobAsync(harness.Message, CancellationToken.None);

        harness.AiPowered.Calls.Should().Be(0);
        harness.WebSearch.Calls.Should().BeGreaterThan(0);
    }

    private sealed class Harness
    {
        public required DiscoveryService Service { get; init; }
        public required DiscoveryJobMessage Message { get; init; }
        public required FakeAiPowered AiPowered { get; init; }
        public required FakeWebSearch WebSearch { get; init; }

        public static Harness Create(string? searchMode)
        {
            var orgId = Guid.NewGuid();
            var searchId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            var message = new DiscoveryJobMessage
            {
                OrgId = orgId,
                SearchId = searchId,
                JobId = jobId,
                IsPretest = true
            };

            var search = new SearchRecord
            {
                Id = searchId,
                OrgId = orgId,
                Name = "Test search",
                ProfileDescription = "Find logistics companies in Texas for outbound B2B outreach tests.",
                CriteriaJson = """{"industry":"Logistics","location":"Texas"}""",
                TargetCompanies = true,
                TargetContacts = true,
                SearchMode = searchMode,
                Status = JobStatuses.Pending
            };

            var webSearch = new FakeWebSearch();
            var aiPowered = new FakeAiPowered();

            var service = new DiscoveryService(
                new FakeDiscoveryJobs(),
                new FakeSearches(search),
                new FakeCompanies(),
                new FakeContacts(),
                webSearch,
                new FakeScraper(),
                new FakeEnrichment(),
                new FakeLinkedInPeople(),
                new FakeContactLinkedIn(),
                new FakeContactData(),
                new FakeMarketData(),
                new FakeOpenAi(),
                aiPowered,
                new FakeLocations(),
                MsOptions.Create(new DiscoveryOptions
                {
                    PretestMaxResults = 3,
                    MaxCompaniesPerSearch = 25,
                    MaxSearchQueries = 2,
                    MaxResultsPerSearchQuery = 5
                }),
                NullLogger<DiscoveryService>.Instance);

            return new Harness
            {
                Service = service,
                Message = message,
                AiPowered = aiPowered,
                WebSearch = webSearch
            };
        }
    }

    private sealed class FakeAiPowered : IAiPoweredDiscoveryService
    {
        public int Calls { get; private set; }

        public Task<(int CompaniesInserted, int ContactsInserted)> RunAsync(
            DiscoveryJobMessage message,
            SearchRecord search,
            WebSearchContext searchContext,
            string? locationHint,
            bool isPretest,
            Func<DiscoveryJobMessage, int, int, CancellationToken, Task<bool>> tryAbort,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult((2, 2));
        }
    }

    private sealed class FakeWebSearch : IWebSearchService
    {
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
            return Task.FromResult<IReadOnlyList<WebSearchResult>>([]);
        }
    }

    private sealed class FakeDiscoveryJobs : IDiscoveryJobRepository
    {
        public Task<bool> ExistsAsync(Guid orgId, Guid jobId, Guid searchId, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task UpdateStatusAsync(
            Guid orgId,
            Guid jobId,
            string status,
            string? errorMessage,
            DateTimeOffset? startedAt,
            DateTimeOffset? completedAt,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task UpdateCountersAsync(
            Guid orgId,
            Guid jobId,
            int companiesFound,
            int contactsFound,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeSearches : ISearchRepository
    {
        private readonly SearchRecord _search;

        public FakeSearches(SearchRecord search) => _search = search;

        public Task<SearchRecord?> GetByIdAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken)
            => Task.FromResult<SearchRecord?>(_search);

        public Task<bool> IsCancelledAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task UpdateStatusAsync(
            Guid orgId,
            Guid searchId,
            string status,
            string? errorMessage,
            DateTimeOffset? startedAt,
            DateTimeOffset? completedAt,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task UpdateCountersAsync(
            Guid orgId,
            Guid searchId,
            int companiesFound,
            int contactsFound,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeCompanies : ICompanyRepository
    {
        public Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<Guid> InsertAsync(
            Guid orgId,
            Guid searchId,
            AiCompanyData company,
            AiExtractionResult extraction,
            CompanyEnrichmentData enrichment,
            CancellationToken cancellationToken)
            => Task.FromResult(Guid.NewGuid());
    }

    private sealed class FakeContacts : IContactRepository
    {
        public Task<bool> ExistsByEmailAsync(Guid orgId, string email, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> ExistsByNameAsync(Guid orgId, Guid? companyId, string fullName, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> ExistsByLinkedInAsync(Guid orgId, string linkedInUrl, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> InsertEvidenceContactAsync(Guid orgId, Guid searchId, Guid companyId, AiContactData contact, EmailValidationResult? emailValidation,
            string? locationHint, CancellationToken cancellationToken)
        {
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
            => Task.FromResult(true);
    }

    private sealed class FakeScraper : IWebScraperService
    {
        public Task<CompanyCandidate> ScrapeCompanyAsync(
            WebSearchResult searchResult,
            string? locationHint,
            CancellationToken cancellationToken)
            => Task.FromResult(new CompanyCandidate { Name = "n/a" });
    }

    private sealed class FakeEnrichment : ICompanyEnrichmentService
    {
        public Task<CompanyEnrichmentData> EnrichAsync(CompanyCandidate candidate, CancellationToken cancellationToken)
            => Task.FromResult(new CompanyEnrichmentData());

        public Task<IReadOnlyList<EmailValidationResult>> ValidateContactEmailsAsync(
            CompanyCandidate candidate,
            IEnumerable<AiContactData> contacts,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<EmailValidationResult>>([]);
    }

    private sealed class FakeLinkedInPeople : ILinkedInPeopleDiscoveryService
    {
        public Task<IReadOnlyList<AiContactData>> DiscoverDecisionMakersAsync(
            string companyName,
            string? domain,
            string? linkedInCompanyUrl,
            CancellationToken cancellationToken, string? country = null)
            => Task.FromResult<IReadOnlyList<AiContactData>>([]);

        public Task<IReadOnlyList<AiContactData>> DiscoverMatchingPeopleAsync(
            SearchRecord search,
            WebSearchContext? context,
            int maxContacts,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AiContactData>>([]);
    }

    private sealed class FakeContactLinkedIn : IContactLinkedInDiscoveryService
    {
        public Task ResolveMissingProfilesAsync(
            IList<AiContactData> contacts,
            string companyName,
            string? domain,
            string? companyLinkedInUrl,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeContactData : IContactDataEnrichmentService
    {
        public Task EnrichAsync(
            IList<AiContactData> contacts,
            CompanyCandidate candidate,
            string companyName,
            string? locationHint,
            CancellationToken cancellationToken, bool allowWebLookup = true, bool allowGuess = true)
            => Task.CompletedTask;
    }

    private sealed class FakeMarketData : ICompanyMarketDataService
    {
        public Task ApplyAsync(
            CompanyEnrichmentData enrichment,
            string companyName,
            string? domain,
            string countryCode,
            string language,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeOpenAi : IOpenAiExtractionService
    {
        public Task<AiExtractionResult> ExtractAsync(
            SearchRecord search,
            CompanyCandidate candidate,
            CancellationToken cancellationToken)
            => Task.FromResult(new AiExtractionResult());

        public Task ScoreContactsAsync(
            SearchRecord search,
            IList<AiContactData> contacts,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeLocations : ILocationResolutionService
    {
        public Task<ResolvedSearchLocation?> ResolveAsync(string? raw, CancellationToken cancellationToken)
            => Task.FromResult<ResolvedSearchLocation?>(null);
    }
}
