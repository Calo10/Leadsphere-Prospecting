using System.Text.Json;
using System.Text.Json.Serialization;
using LeadSphere.Discovery.Function.Models;

namespace LeadSphere.Discovery.Function.Infrastructure;

internal static class ValueNormalizer
{
    public static string? Text(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static string? Url(string? value)
    {
        var text = Text(value);
        if (text is null)
            return null;

        return Uri.TryCreate(text, UriKind.Absolute, out _) ? text : null;
    }

    public static string? SerializeMetadata(object? payload)
    {
        if (payload is null)
            return null;

        var json = JsonSerializer.Serialize(payload, MetadataJsonOptions);
        return json is "{}" or "[]" ? null : json;
    }

    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal static class MetadataBuilder
{
    public static string? ForCompany(AiExtractionResult extraction, CompanyEnrichmentData enrichment)
    {
        var payload = new Dictionary<string, object?>();

        if (extraction.FitScore.HasValue)
            payload["fitScore"] = extraction.FitScore.Value;
        if (extraction.ConfidenceScore.HasValue)
            payload["confidenceScore"] = extraction.ConfidenceScore.Value;

        var summary = ValueNormalizer.Text(extraction.AiSummary);
        if (summary is not null)
            payload["aiSummary"] = summary;

        var buySignal = ValueNormalizer.Text(extraction.BuySignal);
        if (buySignal is not null)
            payload["buySignal"] = buySignal;

        if (enrichment.EnrichmentSources.Count > 0)
            payload["enrichmentSources"] = enrichment.EnrichmentSources;

        if (enrichment.EmailValidations.Count > 0)
            payload["emailValidations"] = enrichment.EmailValidations;

        if (!string.IsNullOrWhiteSpace(enrichment.Ticker))
        {
            payload["stock"] = new
            {
                ticker = enrichment.Ticker,
                price = enrichment.StockPrice,
                changePercent = enrichment.StockChangePercent,
                currency = enrichment.StockCurrency,
                asOf = enrichment.StockAsOf
            };
        }

        if (enrichment.News.Count > 0)
            payload["news"] = enrichment.News;

        return payload.Count == 0 ? null : ValueNormalizer.SerializeMetadata(payload);
    }

    public static string? ForContact(
        EmailValidationResult? emailValidation,
        double? fitScore = null,
        string? aiSummary = null,
        ContactProvenance? provenance = null)
    {
        var payload = new Dictionary<string, object?>();

        if (provenance is not null)
        {
            // Contact Fit Score is 0-1 here (same field the API/UI already read); the 0-100 value and its rubric explanation sit next to it.
            payload["source"] = "ai_search";
            payload["fitScore100"] = provenance.FitScore100;
            payload["fitReason"] = provenance.FitReason;
            payload["confidence"] = Math.Round(provenance.Confidence, 2);
            payload["evidence"] = new { quote = provenance.Evidence, url = provenance.SourceUrl };
            payload["department"] = provenance.Department;
            payload["seniority"] = provenance.Seniority;
            payload["location"] = provenance.Location;
            payload["dataStatus"] = new { email = provenance.EmailStatus, phone = provenance.PhoneStatus, linkedIn = provenance.LinkedInStatus };
            if (provenance.InferredEmail is not null)
                payload["inferredEmail"] = new { value = provenance.InferredEmail, pattern = provenance.EmailPattern, basis = provenance.EmailPatternExample };
            // Automated outreach may use only an address found on a public page or individually verified; inferences and potential matches never qualify.
            payload["outreachEligibleEmail"] = provenance.EmailStatus is "published" or "verified";
            payload["verifiedAt"] = provenance.VerifiedAt;
        }

        if (emailValidation is not null)
        {
            payload["emailValidation"] = new
            {
                status = emailValidation.Status,
                isValidFormat = emailValidation.IsValidFormat,
                hasMxRecord = emailValidation.HasMxRecord
            };
        }

        if (fitScore.HasValue)
            payload["fitScore"] = fitScore.Value;

        var summary = ValueNormalizer.Text(aiSummary);
        if (summary is not null)
            payload["aiSummary"] = summary;

        return payload.Count == 0 ? null : ValueNormalizer.SerializeMetadata(payload);
    }
}
