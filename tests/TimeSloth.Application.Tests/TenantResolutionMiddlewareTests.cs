using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using TimeSloth.Common.Tenancy;
using TimeSloth.Hosting.Auth;
using TimeSloth.Services.Tenancy;

namespace TimeSloth.Application.Tests;

// What each outcome does to the request (ADR-0040 §4). The one that changed: a caller
// with no membership goes on, with NO tenant, so that GET /api/me can answer.
public class TenantResolutionMiddlewareTests
{
    private sealed class StubResolver(TenantResolution result) : ITenantResolver
    {
        public Task<TenantResolution> ResolveAsync(CancellationToken ct = default) => Task.FromResult(result);
    }

    // The real accessor is AsyncLocal: set in here, it would be empty for the caller.
    private sealed class StubAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static async Task<(int Status, bool WentOn, ITenantContext Tenant)> RunAsync(TenantResolution resolution)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([], "TestScheme")),
            Response = { Body = new MemoryStream() }
        };
        var wentOn = false;
        var middleware = new TenantResolutionMiddleware(
            _ => { wentOn = true; return Task.CompletedTask; },
            NullLogger<TenantResolutionMiddleware>.Instance);

        await middleware.InvokeAsync(context, new StubResolver(resolution));

        return (context.Response.StatusCode, wentOn,
            new HttpContextTenantContext(new StubAccessor { HttpContext = context }));
    }

    [Fact]
    public async Task AResolvedTenant_IsPublished()
    {
        var tenantId = Guid.NewGuid();

        var (_, wentOn, tenant) = await RunAsync(TenantResolution.Resolved(tenantId));

        wentOn.Should().BeTrue();
        tenant.TenantIdOrEmpty.Should().Be(tenantId);
    }

    [Fact]
    public async Task NoMembership_GoesOnWithNoTenant()
    {
        var (_, wentOn, tenant) = await RunAsync(TenantResolution.NoMembership);

        wentOn.Should().BeTrue();
        tenant.IsResolved.Should().BeFalse();
        tenant.TenantIdOrEmpty.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task AnInactiveTenant_IsRefusedBeforeAnythingRuns()
    {
        var (status, wentOn, tenant) = await RunAsync(TenantResolution.TenantNotActive);

        status.Should().Be(StatusCodes.Status403Forbidden);
        wentOn.Should().BeFalse();
        tenant.IsResolved.Should().BeFalse();
    }
}
