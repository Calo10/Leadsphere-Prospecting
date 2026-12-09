using FluentAssertions;
using LeadSphere.Discovery.Function.Constants;

namespace LeadSphere.Discovery.Function.Tests;

public class SearchModesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("classic")]
    [InlineData("ClassicSearch")]
    [InlineData("something-else")]
    public void Normalize_defaults_to_classic(string? value)
    {
        SearchModes.Normalize(value).Should().Be(SearchModes.ClassicSearch);
        SearchModes.IsAiPowered(value).Should().BeFalse();
    }

    [Theory]
    [InlineData("AIPoweredSearch")]
    [InlineData("aipoweredsearch")]
    [InlineData(" AIPoweredSearch ")]
    public void Normalize_recognizes_ai_powered(string value)
    {
        SearchModes.Normalize(value).Should().Be(SearchModes.AIPoweredSearch);
        SearchModes.IsAiPowered(value).Should().BeTrue();
    }
}
