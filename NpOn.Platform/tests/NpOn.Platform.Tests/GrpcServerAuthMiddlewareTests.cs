using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;

namespace NpOn.Platform.Tests;

public class GrpcServerAuthMiddlewareTests
{
    [Fact]
    public void GrpcServerAuthMiddleware_MustUseConstructorDiWithoutServiceProviderLocator()
    {
        ConstructorInfo[] ctors = typeof(GrpcServerAuthMiddleware).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(ctors);

        foreach (ConstructorInfo ctor in ctors)
        {
            foreach (ParameterInfo p in ctor.GetParameters())
            {
                Assert.NotEqual(typeof(IServiceProvider), p.ParameterType);
            }
        }
    }

    [Fact]
    public async Task InvokeAsync_RestApiEndpoint_ShouldPassThroughWithoutMtlsOrToken()
    {
        bool nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new GrpcServerAuthMiddleware(
            next,
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Mtls);

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/Account/Login";
        context.Request.ContentType = "application/json";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled, "REST API call should pass through GrpcServerAuthMiddleware to reach controllers.");
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AllowAnonymousEndpoint_ShouldPassThrough()
    {
        bool nextCalled = false;
        RequestDelegate next = _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        };

        var middleware = new GrpcServerAuthMiddleware(
            next,
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Mtls);

        var context = new DefaultHttpContext();
        context.Request.Path = "/some-service/anonymous";
        context.Request.ContentType = "application/grpc";

        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute()),
            "AnonymousEndpoint");
        context.SetEndpoint(endpoint);

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled, "Endpoint with [AllowAnonymous] should bypass GrpcServerAuthMiddleware.");
    }

    [Fact]
    public async Task InvokeAsync_InternalGrpcRequest_WithoutCertOrToken_ShouldReturn401()
    {
        bool nextCalled = false;
        RequestDelegate next = _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        };

        var middleware = new GrpcServerAuthMiddleware(
            next,
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Mtls);

        var context = new DefaultHttpContext();
        context.Request.Path = "/MicroServices.Account.Service.NpOn.IAccountService.IAuthenticationService/SomeInternalAction";
        context.Request.ContentType = "application/grpc";

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled, "Internal gRPC request without mTLS or JWT should be blocked.");
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public void InterServiceAuthOptions_DefaultRestApiPathPrefixes_ContainsExpectedPrefixes()
    {
        var opts = new InterServiceAuthOptions();
        Assert.Equal(["/api", "/v1", "/v2", "/v3"], opts.RestApiPathPrefixes);
    }

    [Theory]
    [InlineData("/v1/Account/Login")]
    [InlineData("/api/v1/Account/Login")]
    [InlineData("/v2/GatewayHealth/ping")]
    [InlineData("/v3/GatewayHealth/ping")]
    public async Task InvokeAsync_VersionedRestPrefixes_OnMixedHost_ShouldPassThrough(string path)
    {
        bool nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new GrpcServerAuthMiddleware(
            next,
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: false);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "MatchedRestEndpoint"));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled, $"REST path '{path}' should pass through on mixed REST+gRPC host.");
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/v1/nonexistent")]
    [InlineData("/api/v1/nonexistent")]
    [InlineData("/unknown/route/here")]
    public async Task InvokeAsync_UnmatchedNonGrpcHttpPath_OnMixedHost_ShouldPassThroughFor404(string path)
    {
        bool nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        };

        var middleware = new GrpcServerAuthMiddleware(
            next,
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: false);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        // endpoint is null -> unmatched HTTP route on mixed REST+gRPC host

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled, $"Unmatched HTTP route '{path}' must pass through so ASP.NET Core returns 404 instead of 401.");
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/v1/nonexistent")]
    [InlineData("/api/v1/Account/Login")]
    [InlineData("/unknown/route")]
    public async Task InvokeAsync_NonGrpcPath_OnStrictMicroserviceHost_ShouldReturn401FailClosed(string path)
    {
        bool nextCalled = false;
        var middleware = new GrpcServerAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: true);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = "application/json";

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/v1/Account/Login", false)]
    [InlineData("/api/v1/Account/Login", false)]
    [InlineData("/v1/unknown", false)]
    [InlineData("/v1/Account/Login", true)]
    [InlineData("/api/v1/Account/Login", true)]
    public async Task InvokeAsync_ApplicationGrpc_ShouldAlwaysReturn401FailClosedWithoutS2SAuth(
        string path,
        bool protectAllNonAnonymousEndpoints)
    {
        bool nextCalled = false;
        var middleware = new GrpcServerAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: protectAllNonAnonymousEndpoints);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = "application/grpc";

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled, $"gRPC request to '{path}' without S2S credentials must fail closed.");
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_CustomRestApiPathPrefixes_ShouldOverrideDefaults()
    {
        bool nextCalled = false;
        var opts = Options.Create(new InterServiceAuthOptions
        {
            RequireAuth = true,
            AuthMode = EInterServiceAuthMode.Jwt,
            RestApiPathPrefixes = ["/custom-api"]
        });

        var middleware = new GrpcServerAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<GrpcServerAuthMiddleware>.Instance,
            authOptions: opts);

        var allowedCtx = new DefaultHttpContext();
        allowedCtx.Request.Path = "/custom-api/ping";
        allowedCtx.Request.ContentType = "application/json";
        allowedCtx.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "CustomEndpoint"));
        await middleware.InvokeAsync(allowedCtx);
        Assert.True(nextCalled);

        nextCalled = false;
        var blockedCtx = new DefaultHttpContext();
        blockedCtx.Request.Path = "/v1/ping";
        blockedCtx.Request.ContentType = "application/json";
        blockedCtx.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "MatchedNonWhitelistedEndpoint"));
        await middleware.InvokeAsync(blockedCtx);
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, blockedCtx.Response.StatusCode);
    }

    [Fact]
    public async Task UseGrpcServerAuth_KestrelMixedHost_Returns404ForUnknownHttp_And401ForUnauthenticatedGrpc()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http1);
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2);
        });
        builder.Services.Configure<InterServiceAuthOptions>(o =>
        {
            o.RequireAuth = true;
            o.AuthMode = EInterServiceAuthMode.Jwt;
            o.RestApiPathPrefixes = ["/api", "/v1", "/v2", "/v3"];
        });

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseGrpcServerAuth(
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: false);

        app.MapGet("/v1/ping", () => Results.Ok("v1-ok"));
        app.MapGet("/api/v1/ping", () => Results.Ok("api-v1-ok"));

        await app.StartAsync();
        try
        {
            string[] addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
            string http1Address = addresses[0];
            string http2Address = addresses[1];

            using var httpClient = new HttpClient { BaseAddress = new Uri(http1Address) };

            HttpResponseMessage v1Resp = await httpClient.GetAsync("/v1/ping");
            Assert.Equal(HttpStatusCode.OK, v1Resp.StatusCode);

            HttpResponseMessage apiV1Resp = await httpClient.GetAsync("/api/v1/ping");
            Assert.Equal(HttpStatusCode.OK, apiV1Resp.StatusCode);

            HttpResponseMessage notFoundResp = await httpClient.GetAsync("/v1/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);

            using var h2Client = new HttpClient { BaseAddress = new Uri(http2Address) };
            using var grpcReq = new HttpRequestMessage(HttpMethod.Post, "/v1/does-not-exist")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            HttpResponseMessage grpcResp = await h2Client.SendAsync(grpcReq);
            Assert.Equal(HttpStatusCode.Unauthorized, grpcResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
