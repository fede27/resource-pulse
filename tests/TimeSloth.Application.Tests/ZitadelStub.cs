using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using TimeSloth.Services.Identity.Login;

namespace TimeSloth.Application.Tests;

/// <summary>
/// Zitadel as the login service sees it: canned answers by method and path, every
/// call recorded. Bodies are copied from a running v4.15.0.
/// </summary>
internal sealed class ZitadelStub : HttpMessageHandler
{
    public sealed record Call(string Method, string Path, JsonNode? Body);

    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = [];

    private readonly HashSet<string> _refuseOnce = [];

    public List<Call> Calls { get; } = [];

    public IEnumerable<string> Paths => Calls.Select(c => $"{c.Method} {c.Path}");

    public ZitadelStub Answers(string route, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        _answers[route] = (status, body);
        return this;
    }

    /// <summary>A refusal in Zitadel's shape: gRPC code, message, error id.</summary>
    public ZitadelStub Refuses(string route, string errorId, HttpStatusCode status = HttpStatusCode.BadRequest, int code = 3) =>
        Answers(route, $$"""{"code":{{code}},"message":"No ({{errorId}})","details":[{"@type":"t","id":"{{errorId}}","message":"No"}]}""", status);

    /// <summary>The first call is refused, the following ones get the planned answer.</summary>
    public ZitadelStub RefusesOnce(string route)
    {
        _refuseOnce.Add(route);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.PathAndQuery;
        var raw = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Calls.Add(new Call(request.Method.Method, path, raw is null ? null : JsonNode.Parse(raw)));

        // An unplanned call is a failed one, never a silent success.
        var (status, body) = !_refuseOnce.Remove($"{request.Method.Method} {path}") && _answers.TryGetValue($"{request.Method.Method} {path}", out var answer)
            ? answer
            : (HttpStatusCode.NotFound, """{"code":5,"message":"unplanned call"}""");

        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public ZitadelLoginService Service(PasswordResetQueue? resets = null, LoginPageSettings? page = null) =>
        new(new HttpClient(this) { BaseAddress = new Uri("https://auth.example.test") },
            page ?? LoginPageSettings.From("https://app.example.test"),
            resets ?? new PasswordResetQueue(TimeProvider.System),
            NullLogger<ZitadelLoginService>.Instance);
}
