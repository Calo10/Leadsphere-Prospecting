using FluentAssertions;
using LeadSphere.Discovery.Function.Services;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class EmailPatternInferenceTests
{
    [Fact]
    public void Observed_first_dot_last_is_applied_to_one_other_person()
    {
        var pattern = EmailPatternInference.Observe([("Jane Doe", "jane.doe@acme.com")], "acme.com");
        pattern.Should().NotBeNull();
        pattern!.Name.Should().Be("first.last");
        pattern.ExampleEmail.Should().Be("jane.doe@acme.com");
        EmailPatternInference.Apply(pattern, "John Smith", "acme.com").Should().Be("john.smith@acme.com");
    }

    [Fact]
    public void Accents_and_middle_names_use_first_and_last_tokens()
    {
        var pattern = EmailPatternInference.Observe([("María José García", "maria.garcia@acme.com")], "acme.com");
        pattern!.Name.Should().Be("first.last");
        EmailPatternInference.Apply(pattern, "Álvaro Núñez", "acme.com").Should().Be("alvaro.nunez@acme.com");
    }

    [Fact]
    public void No_pattern_without_a_published_personal_address()
    {
        EmailPatternInference.Observe([], "acme.com").Should().BeNull();
        EmailPatternInference.Observe([("Jane Doe", "info@acme.com")], "acme.com").Should().BeNull();
        EmailPatternInference.Observe([("Jane Doe", "jane.doe@other.com")], "acme.com").Should().BeNull();
    }

    [Fact]
    public void Conflicting_or_single_word_evidence_infers_nothing()
    {
        EmailPatternInference.Observe([("Jane Doe", "jane.doe@acme.com"), ("John Smith", "jsmith@acme.com")], "acme.com").Should().BeNull();
        EmailPatternInference.Observe([("Jane Doe", "jane@acme.com")], "acme.com").Should().BeNull();
    }

    [Fact]
    public void Names_that_cannot_be_split_safely_get_no_address()
    {
        var pattern = EmailPatternInference.Observe([("Jane Doe", "jdoe@acme.com")], "acme.com")!;
        pattern.Name.Should().Be("flast");
        EmailPatternInference.Apply(pattern, "Cher", "acme.com").Should().BeNull();
        EmailPatternInference.Apply(pattern, "Li X", "acme.com").Should().BeNull();
    }

    [Fact]
    public void Provenance_payload_marks_inference_as_not_outreach_eligible()
    {
        var p = new LeadSphere.Discovery.Function.Models.ContactProvenance { EmailStatus = "inferred", InferredEmail = "john.smith@acme.com", EmailPattern = "first.last", EmailPatternExample = "jane.doe@acme.com", PhoneStatus = "direct", LinkedInStatus = "potential" };
        var json = LeadSphere.Discovery.Function.Infrastructure.MetadataBuilder.ForContact(null, 0.8, null, p)!;
        json.Should().Contain("\"outreachEligibleEmail\":false").And.Contain("inferredEmail").And.Contain("potential");
    }

    [Fact]
    public void Assumed_pattern_is_first_last_with_no_support_and_applies_to_a_full_name()
    {
        var p = EmailPatternInference.Assume();
        Assert.Equal("first.last", p.Name);
        Assert.Equal(0, p.Support);
        Assert.Equal("jane.doe@acme.com", EmailPatternInference.Apply(p, "Jane Doe", "ACME.com"));
        Assert.Null(EmailPatternInference.Apply(p, "Madonna", "acme.com"));
    }
}
