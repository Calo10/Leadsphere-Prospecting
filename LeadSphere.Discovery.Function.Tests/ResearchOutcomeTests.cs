using LeadSphere.Discovery.Function.Services;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class ResearchOutcomeTests
{
    [Theory]
    [InlineData("{\"companies\":[{\"name\":\"A\"}]}", "stop", 1, "Ok")]
    [InlineData("{\"companies\": []}", "stop", 0, "GenuineEmpty")]           // model knows no further matches
    [InlineData("[]", "stop", 0, "GenuineEmpty")]
    [InlineData("", "length", 0, "Truncated")]                               // output budget spent by reasoning
    [InlineData("{\"companies\":[{\"na", "length", 0, "Truncated")]
    [InlineData(null, null, 0, "CallFailed")]                                // HTTP error / no content
    [InlineData("Sorry, I cannot help", "stop", 0, "ParseFailed")]
    [InlineData("{\"foo\":1}", "stop", 0, "ParseFailed")]
    public void Classifies_research_responses(string? content, string? finish, int parsed, string expected) =>
        Assert.Equal(expected, AiPoweredDiscoveryService.ClassifyResearch(content, finish, parsed).ToString());
}
