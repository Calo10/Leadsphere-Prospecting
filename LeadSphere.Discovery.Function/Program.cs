using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        services.Configure<DiscoveryOptions>(context.Configuration.GetSection(DiscoveryOptions.SectionName));
        services.Configure<WebSearchOptions>(context.Configuration.GetSection(WebSearchOptions.SectionName));
        services.Configure<OpenAiOptions>(context.Configuration.GetSection(OpenAiOptions.SectionName));
        services.Configure<AIPoweredSearchOptions>(context.Configuration.GetSection(AIPoweredSearchOptions.SectionName));
        services.Configure<SignalEvaluationOptions>(context.Configuration.GetSection(SignalEvaluationOptions.SectionName));

        services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();

        // Nexa Billing (Phase 6): AI metering of discovery. Mode = BillingEnforcement:Mode (default Disabled: no billing calls).
        services.Configure<LeadSphere.Discovery.Function.Billing.DiscoveryBillingOptions>(
            context.Configuration.GetSection(LeadSphere.Discovery.Function.Billing.DiscoveryBillingOptions.SectionName));
        services.Configure<LeadSphere.Discovery.Function.Billing.DiscoveryMeteringOptions>(
            context.Configuration.GetSection(LeadSphere.Discovery.Function.Billing.DiscoveryMeteringOptions.SectionName));
        Nexa.Billing.Client.BillingClientServiceCollectionExtensions.AddNexaBillingClient(services, context.Configuration);
        services.AddSingleton<LeadSphere.Discovery.Function.Billing.IAiMeterStore, LeadSphere.Discovery.Function.Billing.SqlAiMeterStore>();
        services.AddScoped<LeadSphere.Discovery.Function.Billing.IDiscoveryAiMeter, LeadSphere.Discovery.Function.Billing.DiscoveryAiMeter>();
        services.AddScoped<LeadSphere.Discovery.Function.Billing.IProviderMeter, LeadSphere.Discovery.Function.Billing.ProviderMeter>();
        services.AddScoped<LeadSphere.Discovery.Function.Billing.IDiscoveryLimits, LeadSphere.Discovery.Function.Billing.DiscoveryLimits>();

        services.AddScoped<ISearchRepository, SearchRepository>();
        services.AddScoped<IDiscoveryJobRepository, DiscoveryJobRepository>();
        services.AddScoped<ICompanyRepository, CompanyRepository>();
        services.AddScoped<IContactRepository, ContactRepository>();
        services.AddScoped<ISignalRepository, SignalRepository>();
        services.AddScoped<ISignalIntelligenceCollector, SignalIntelligenceCollector>();
        services.AddScoped<LeadSphere.Discovery.Function.Billing.IMonitoringPolicy, LeadSphere.Discovery.Function.Billing.MonitoringPolicy>();
        services.AddScoped<ISignalEvaluationService, SignalEvaluationService>();

        services.AddScoped<ILocationResolutionService, LocationResolutionService>();
        services.AddScoped<IWebSearchService, WebSearchService>();
        services.AddScoped<IWebScraperService, WebScraperService>();
        services.AddScoped<ICompanyEnrichmentService, CompanyEnrichmentService>();
        services.AddScoped<ICompanyMarketDataService, CompanyMarketDataService>();
        services.AddScoped<ILinkedInPeopleDiscoveryService, LinkedInPeopleDiscoveryService>();
        services.AddScoped<IContactLinkedInDiscoveryService, ContactLinkedInDiscoveryService>();
        services.AddScoped<IContactDataEnrichmentService, ContactDataEnrichmentService>();
        services.AddScoped<ICompanyContactStage, CompanyContactStage>();
        services.AddScoped<ILogoResolutionService, LogoResolutionService>();
        services.AddScoped<IEmailValidationService, EmailValidationService>();
        services.AddScoped<IOpenAiExtractionService, OpenAiExtractionService>();
        services.AddScoped<IContactEvidenceCollector, ContactEvidenceCollector>();
        services.AddScoped<IAiContactDiscoveryService, AiContactDiscoveryService>();
        services.AddOptions<LeadSphere.Discovery.Function.Research.ResearchOptions>().Bind(context.Configuration.GetSection(LeadSphere.Discovery.Function.Research.ResearchOptions.SectionName));
        services.AddSingleton<LeadSphere.Discovery.Function.Research.IResearchStore, LeadSphere.Discovery.Function.Research.SqlResearchStore>();
        services.AddScoped<LeadSphere.Discovery.Function.Research.IResearchProvider, LeadSphere.Discovery.Function.Research.SerpApiResearchProvider>();
        services.AddScoped<LeadSphere.Discovery.Function.Research.IModelJsonClient, LeadSphere.Discovery.Function.Research.ModelJsonClient>();
        services.AddOptions<LeadSphere.Discovery.Function.Intelligence.IntelOptions>().Bind(context.Configuration.GetSection("Intelligence"));
        services.AddSingleton<LeadSphere.Discovery.Function.Intelligence.IIntelStore, LeadSphere.Discovery.Function.Intelligence.SqlIntelStore>();
        services.AddScoped<LeadSphere.Discovery.Function.Intelligence.IIntelligence, LeadSphere.Discovery.Function.Intelligence.IntelligenceService>();
        services.AddScoped<LeadSphere.Discovery.Function.Intelligence.IIntelRetention, LeadSphere.Discovery.Function.Intelligence.IntelRetentionService>();
        services.AddScoped<LeadSphere.Discovery.Function.Research.IGroundedCompanyDiscovery, LeadSphere.Discovery.Function.Research.GroundedCompanyDiscovery>();
        services.AddScoped<IAiPoweredDiscoveryService, AiPoweredDiscoveryService>();
        services.AddScoped<IDiscoveryService, DiscoveryService>();

        services.AddHttpClient("WebSearch", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddHttpClient("WebScraper", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
        });

        // Company sites named by the model: untrusted hosts. Connect only to public addresses (also on redirects).
        services.AddHttpClient(LeadSphere.Discovery.Function.Services.ContactEvidenceCollector.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = LeadSphere.Discovery.Function.Infrastructure.PublicHostGuard.ConnectAsync,
                MaxAutomaticRedirections = 3,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddHttpClient("MarketData", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (compatible; LeadSphereDiscovery/1.0)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, application/rss+xml, application/xml, text/xml");
        });

        services.AddHttpClient("OpenAI", client =>
        {
            // Reasoning deployments (leadsphere-discovery) can take minutes per research batch.
            client.Timeout = TimeSpan.FromMinutes(6);
        });
    })
    .Build();

host.Run();
