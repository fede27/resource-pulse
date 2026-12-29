using TimeSloth.Domain.Access;
using TimeSloth.Mail;
using TimeSloth.Services.Access;

namespace TimeSloth.Application.Tests;

// The templates are files nobody compiles: these render each of them.
public class MailTemplatesTests
{
    private static readonly MailTemplates Templates = new();

    private static InvitationMailModel Model(AppRole role) =>
        new("Rossi & Figli <srl>", "anna@example.com", role.ToString(), "https://app.example.com/");

    public static TheoryData<string, AppRole> Invitations()
    {
        var data = new TheoryData<string, AppRole>();
        foreach (var language in new[] { "it", "en" })
            foreach (var role in Enum.GetValues<AppRole>())
                data.Add(language, role);
        return data;
    }

    // A role without its sentence would leave a hole, so every one is looked for.
    [Theory]
    [MemberData(nameof(Invitations))]
    public async Task TheInvitation_SaysWhoWhereAndAsWhat(string language, AppRole role)
    {
        var mail = await Templates.RenderAsync(InvitationMailModel.Template, language, "anna@example.com", Model(role));

        mail.Subject.Should().EndWith(": Rossi & Figli <srl>").And.NotContain("\n");
        foreach (var piece in new[] { role.ToString(), "anna@example.com", "https://app.example.com/" })
        {
            mail.Text.Should().Contain(piece);
            mail.Html.Should().Contain(piece);
        }

        mail.Text.Should().Contain("Rossi & Figli <srl>");
        mail.Html.Should().Contain("Rossi &amp; Figli &lt;srl&gt;").And.NotContain("<srl>");
        mail.Html.Should().Contain($"<html lang=\"{language}\">").And.Contain("<h1>").And.Contain("</html>");
        (mail.Text + mail.Html).Should().NotContain("{{").And.NotContain("{%").And.NotContain("&lt;h1&gt;");
    }

    [Fact]
    public async Task AValueTheModelLacks_IsAnError()
    {
        await FluentActions.Awaiting(() =>
                Templates.RenderAsync(InvitationMailModel.Template, "it", "a@b.it", new { Organization = "Acme" }))
            .Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData("it", true)]
    [InlineData("en", true)]
    [InlineData("fr", false)]
    public void OnlyWrittenLanguagesExist(string language, bool exists) =>
        Templates.Exists(InvitationMailModel.Template, language).Should().Be(exists);
}
