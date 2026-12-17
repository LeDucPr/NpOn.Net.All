using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Platform.Tests;

[Collection("SecurityHardeningEnv")]
public class SecurityHardeningTests
{
    [Fact]
    public void ContextService_GetIp_ReadsRemoteIpAddressAndIgnoresSpoofedXForwardedForHeader()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.25");
        httpContext.Request.Headers["X-Forwarded-For"] = "203.0.113.99, 10.0.0.1";
        httpContext.Request.Headers["X-Real-IP"] = "203.0.113.88";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var contextService = new ContextService(
            NullLogger<ContextService>.Instance,
            accessor,
            new JwksKeyProvider(),
            Options.Create(new EdgeSecurityOptions()));

        Assert.Equal("198.51.100.25", contextService.GetIp());

        // IPv6 loopback normalizes to 127.0.0.1; IPv4-mapped IPv6 unwraps cleanly
        httpContext.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        Assert.Equal("127.0.0.1", contextService.GetIp());

        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.44").MapToIPv6();
        Assert.Equal("192.0.2.44", contextService.GetIp());
    }

    [Fact]
    public void InterServiceTokenService_ProductionGuard_RejectsMissingOrDefaultSecret_AndAcceptsStrongSecret()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");

            Assert.Throws<InvalidOperationException>(() => new InterServiceTokenService(""));
            Assert.Throws<InvalidOperationException>(() => new InterServiceTokenService("   "));
            Assert.Throws<InvalidOperationException>(() =>
                new InterServiceTokenService(InterServiceTokenService.DefaultDevPlaceholderSecret));

            var prodService = new InterServiceTokenService("Super-Strong-Production-Secret-Key-At-Least-32-Chars!");
            string token = prodService.GenerateToken("SSO");
            Assert.True(prodService.ValidateToken(token, out var principal));
            Assert.Equal("SSO", principal?.FindFirst("service_name")?.Value);

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            var devService = new InterServiceTokenService("");
            string devToken = devService.GenerateToken("AccountService");
            Assert.True(devService.ValidateToken(devToken, out var devPrincipal));
            Assert.Equal("AccountService", devPrincipal?.FindFirst("service_name")?.Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", originalEnv);
        }
    }

    [Fact]
    public void CommonProgram_ResolveAndValidateInterServiceSecret_EnforcesNonDefaultOutsideDevelopment()
    {
        Assert.Throws<InvalidOperationException>(() =>
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: false, interServiceSecret: null));
        Assert.Throws<InvalidOperationException>(() =>
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: false, interServiceSecret: ""));
        Assert.Throws<InvalidOperationException>(() =>
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: false, interServiceSecret: "   "));
        Assert.Throws<InvalidOperationException>(() =>
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: false, InterServiceTokenService.DefaultDevPlaceholderSecret));

        const string customSecret = "Prod-Secret-Key-At-Least-32-Chars-Strong-Value!";
        Assert.Equal(
            customSecret,
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: false, customSecret));

        Assert.Equal(
            InterServiceTokenService.DefaultDevPlaceholderSecret,
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: true, interServiceSecret: null));
        Assert.Equal(
            InterServiceTokenService.DefaultDevPlaceholderSecret,
            CommonProgram.ResolveAndValidateInterServiceSecret(isDevelopment: true, InterServiceTokenService.DefaultDevPlaceholderSecret));
    }

    [Fact]
    public async Task RateLimiter_AuthStrictPolicy_Enforces10ReqPerMin_AndReturns429WithRetryAfter()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimiter(CommonProgram.ConfigureDefaultRateLimiter);

        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapGet("/auth/login", () => Results.Ok("ok"))
            .RequireRateLimiting(CommonProgram.RateLimitPolicyAuthStrict);
        app.MapGet("/api/ping", () => Results.Ok("pong"))
            .RequireRateLimiting(CommonProgram.RateLimitPolicyApiDefault);

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            for (int i = 0; i < 10; i++)
            {
                using var okResp = await client.GetAsync("/auth/login");
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            }

            using var throttledResp = await client.GetAsync("/auth/login");
            Assert.Equal(HttpStatusCode.TooManyRequests, throttledResp.StatusCode);
            Assert.True(throttledResp.Headers.Contains("Retry-After"));

            using var apiResp = await client.GetAsync("/api/ping");
            Assert.Equal(HttpStatusCode.OK, apiResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
