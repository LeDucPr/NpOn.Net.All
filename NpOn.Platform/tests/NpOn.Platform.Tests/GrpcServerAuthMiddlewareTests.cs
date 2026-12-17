using System.Reflection;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Grpc.Auth;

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
}
