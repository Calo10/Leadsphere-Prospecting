using FluentAssertions;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Services;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public sealed class ContactVerificationTests
{
    [Theory]
    [InlineData("Ricardo Amper - Founder & CEO at Incode", null, "Incode", "incode.com", true)]
    [InlineData("Ana Mora - CTO - Avantica", null, "Avantica", "avantica.net", true)]
    [InlineData("Chamath P - CEO at 8090 and Social Capital", "He mentioned Bluehouse Labs once", "Bluehouse Labs", "bluehouselabs.co", false)]
    [InlineData("Luis Rojas - Former CEO at Avantica", null, "Avantica", "avantica.net", false)]
    public void Only_people_placed_at_the_company_are_kept(string title, string? snippet, string company, string domain, bool expected) =>
        ContactVerification.WorksAt(new AiContactData { SourceTitle = title, SourceSnippet = snippet }, company, domain).Should().Be(expected);

    [Fact]
    public void The_country_is_searched_apart_from_the_company_name()
    {
        ContactVerification.SplitCountry("Grey Group Costa Rica", "Grey Group Costa Rica").Should().Be(("Grey Group", "Costa Rica"));
        ContactVerification.SplitCountry("Evertec", "Evertec (Costa Rica)").Should().Be(("Evertec", "Costa Rica"));
        ContactVerification.SplitCountry("Avantica", "Avantica").Should().Be(("Avantica", (string?)null));
    }

    [Fact]
    public void Year_lists_are_not_phones_and_only_published_inboxes_are_used()
    {
        ContactVerification.IsPlausiblePhone("+202620222023202420252026").Should().BeFalse();
        ContactVerification.IsPlausiblePhone("+506 2222 3333").Should().BeTrue();
        var site = new CompanyCandidate { PublishedEmails = ["jobs@acme.com", "info@acme.com"] };
        ContactVerification.CompanyEmail(site).Should().Be("info@acme.com");
        ContactVerification.CompanyEmail(new CompanyCandidate()).Should().BeNull();
    }
}
