using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using TimeSloth.Hosting.Auth;

namespace TimeSloth.Application.Tests;

// The verified email under Zitadel comes from userinfo, because the access token
// never carries it (found on the first deploy, 2026-12-23). What matters here is
// what must NOT become a verified address: an unverified one, a failed call, a
// request without a bearer token. Each must answer null, so the caller stays a
// non-member.
public class ZitadelUserInfoProfileSourceTests
{
    private const string UserInfoEndpoint = "https://auth.example.test/oidc/v1/userinfo";

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FixedJwtOptions(JwtBearerOptions options) : IOptionsMonitor<JwtBearerOptions>
    {
        public JwtBearerOptions CurrentValue => options;
        public JwtBearerOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<JwtBearerOptions, string?> listener) => null;
    }

    private static (ZitadelUserInfoProfileSource Source, RecordingHandler Handler) Build(
        HttpStatusCode status,
        string body,
        string? authorization = "Bearer the-access-token",
        bool authenticated = true)
    {
        var context = new DefaultHttpContext
        {
            User = authenticated
                ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "sub-1")], "Bearer"))
                : new ClaimsPrincipal(new ClaimsIdentity())
        };
        if (authorization is not null)
            context.Request.Headers.Authorization = authorization;

        var handler = new RecordingHandler(status, body);
        var options = new JwtBearerOptions
        {
            ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration { UserInfoEndpoint = UserInfoEndpoint })
        };

        var source = new ZitadelUserInfoProfileSource(
            new HttpContextAccessor { HttpContext = context },
            new SingleClientFactory(handler),
            new FixedJwtOptions(options),
            NullLogger<ZitadelUserInfoProfileSource>.Instance);

        return (source, handler);
    }

    [Fact]
    public async Task VerifiedEmail_IsReturned_FromTheDiscoveredEndpoint_WithTheCallersToken()
    {
        var (source, handler) = Build(HttpStatusCode.OK,
            """{"sub":"sub-1","email":"anna@x.com","email_verified":true,"name":"Anna Blu"}""");

        var profile = await source.GetAsync();

        profile.Should().Be(new TimeSloth.Services.Access.VerifiedProfile("anna@x.com", "Anna Blu"));
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri.Should().Be(new Uri(UserInfoEndpoint));
        request.Headers.Authorization!.Scheme.Should().Be("Bearer");
        request.Headers.Authorization.Parameter.Should().Be("the-access-token");
    }

    // The whole point of asking the provider: an address nobody proved to own must
    // not claim a grant.
    [Theory]
    [InlineData("""{"email":"anna@x.com","email_verified":false}""")]
    [InlineData("""{"email":"anna@x.com"}""")]
    [InlineData("""{"email":"anna@x.com","email_verified":"true"}""")]
    [InlineData("""{"email_verified":true}""")]
    [InlineData("""{"email":"  ","email_verified":true}""")]
    [InlineData("""[]""")]
    public async Task UnverifiedOrMissingEmail_IsNull(string body)
    {
        var (source, _) = Build(HttpStatusCode.OK, body);

        (await source.GetAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FailedCall_IsNull(HttpStatusCode status)
    {
        var (source, _) = Build(status, """{"email":"anna@x.com","email_verified":true}""");

        (await source.GetAsync()).Should().BeNull();
    }

    [Fact]
    public async Task UnreadableBody_IsNull()
    {
        var (source, _) = Build(HttpStatusCode.OK, "not json");

        (await source.GetAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer ")]
    public async Task NoBearerToken_DoesNotCallTheProvider(string? authorization)
    {
        var (source, handler) = Build(HttpStatusCode.OK,
            """{"email":"anna@x.com","email_verified":true}""", authorization);

        (await source.GetAsync()).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unauthenticated_DoesNotCallTheProvider()
    {
        var (source, handler) = Build(HttpStatusCode.OK,
            """{"email":"anna@x.com","email_verified":true}""", authenticated: false);

        (await source.GetAsync()).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    // Access resolution and GET /api/me ask in the same request.
    [Fact]
    public async Task TheProviderIsAskedOncePerRequest()
    {
        var (source, handler) = Build(HttpStatusCode.OK,
            """{"email":"anna@x.com","email_verified":true}""");

        await source.GetAsync();
        await source.GetAsync();

        handler.Requests.Should().ContainSingle();
    }
}
