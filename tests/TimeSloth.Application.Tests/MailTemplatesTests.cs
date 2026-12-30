using TimeSloth.Domain.Access;
using TimeSloth.Mail;
using TimeSloth.Services.Access;

namespace TimeSloth.Application.Tests;

// The templates are files nobody compiles: these render each of them.
public class MailTemplatesTests
{
    private static readonly MailTemplates Templates = new();

    private const string Link = "https://app.example.com/login/invite#tok-1_2";

    private static InvitationMailModel Model(AppRole role, string invitedBy = "Mario <Rossi>") =>
        new("Rossi & Figli <srl>", "anna@example.com", role.ToString(), invitedBy, Link,
            new DateTime(2027, 1, 7, 10, 0, 0, DateTimeKind.Utc), "https://app.example.com/");

    private static readonly Dictionary<(string, AppRole), string> WhatTheyCanDo = new()
    {
        [("it", AppRole.Viewer)] = "potrai consultare la pianificazione.",
        [("it", AppRole.Planner)] = "potrai consultare e modificare la pianificazione.",
        [("it", AppRole.Owner)] = "potrai gestire la pianificazione, l’organizzazione e gli utenti.",
        [("en", AppRole.Viewer)] = "able to view the plan.",
        [("en", AppRole.Planner)] = "able to view and change the plan.",
        [("en", AppRole.Owner)] = "able to manage the plan, the organization and its users.",
    };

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

        mail.Subject.Should().StartWith("Mario <Rossi> ").And.NotContain("\n");
        mail.Text.Should().Contain(WhatTheyCanDo[(language, role)]);
        foreach (var piece in new[] { "anna@example.com", Link, language == "it" ? "7 gennaio 2027" : "7 January 2027" })
        {
            mail.Text.Should().Contain(piece);
            mail.Html.Should().Contain(piece);
        }

        mail.Text.Should().Contain("Rossi & Figli <srl>");
        mail.Html.Should().Contain("Rossi &amp; Figli &lt;srl&gt;").And.NotContain("<srl>");
        mail.Html.Should().Contain($"<html lang=\"{language}\">").And.Contain("<h1>").And.Contain("</html>");
        (mail.Text + mail.Html).Should().NotContain("{{").And.NotContain("{%").And.NotContain("&lt;h1&gt;");
    }

    // Made by an operator, it has no person to name.
    [Theory]
    [InlineData("it", "Rossi & Figli <srl> ti invita in TimeSloth")]
    [InlineData("en", "Rossi & Figli <srl> invites you to TimeSloth")]
    public async Task WithNobodyToName_TheOrganizationInvites(string language, string subject)
    {
        var mail = await Templates.RenderAsync(
            InvitationMailModel.Template, language, "anna@example.com", Model(AppRole.Viewer, invitedBy: ""));

        mail.Subject.Should().Be(subject);
        mail.Text.Should().Contain(subject);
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
