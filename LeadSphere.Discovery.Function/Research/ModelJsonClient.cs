using System.Text;
using System.Text.Json;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Research;

/// <summary>One metered JSON call to the discovery deployment (gpt-5-mini). Real tokens are recorded by <see cref="IDiscoveryAiMeter"/>.</summary>
public interface IModelJsonClient
{
    Task<JsonDocument?> CompleteAsync(string operation, string system, string user, int maxTokens, CancellationToken ct);
}

public sealed class ModelJsonClient : IModelJsonClient
{
    private readonly IHttpClientFactory _http;
    private readonly OpenAiOptions _openAi;
    private readonly IDiscoveryAiMeter? _meter;
    private readonly ILogger<ModelJsonClient> _logger;

    public ModelJsonClient(IHttpClientFactory http, IOptions<OpenAiOptions> openAi, ILogger<ModelJsonClient> logger, IDiscoveryAiMeter? meter = null)
    {
        _http = http;
        _openAi = openAi.Value;
        _meter = meter;
        _logger = logger;
    }

    public async Task<JsonDocument?> CompleteAsync(string operation, string system, string user, int maxTokens, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey)) throw new InvalidOperationException("OpenAI:ApiKey is not configured.");
        var azure = string.Equals(_openAi.Provider, "Azure", StringComparison.OrdinalIgnoreCase);
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = new object[] { new { role = "system", content = system }, new { role = "user", content = user } },
            ["max_completion_tokens"] = maxTokens,
            ["response_format"] = new { type = "json_object" },
            ["reasoning_effort"] = _openAi.ReasoningEffortFor(operation) ?? "low",
        };
        if (!azure) payload["model"] = _openAi.Model;
        var client = _http.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, azure
            ? new Uri($"{_openAi.Endpoint.TrimEnd('/')}/openai/deployments/{_openAi.Deployment}/chat/completions?api-version={_openAi.ApiVersion}")
            : new Uri(new Uri(_openAi.BaseUrl, UriKind.Absolute), "chat/completions"));
        if (azure) request.Headers.TryAddWithoutValidation("api-key", _openAi.ApiKey);
        else request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_openAi.ApiKey}");
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        async Task<(int Status, string Body)> Send(CancellationToken token)
        {
            using var response = await client.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        var (status, body) = _meter is null ? await Send(ct) : await _meter.InvokeAsync(operation, _openAi.Deployment, system, user, maxTokens, Send, ct);
        if (status is < 200 or >= 300)
        {
            _logger.LogWarning("{Operation} model call failed with status {Status}", operation, status);
            return null;
        }
        using var envelope = JsonDocument.Parse(body);
        var text = envelope.RootElement.GetProperty("choices")[0].GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonDocument.Parse(text); }
        catch (JsonException) { return null; }
    }
}
