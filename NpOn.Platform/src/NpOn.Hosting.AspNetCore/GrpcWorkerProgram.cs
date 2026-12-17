using Microsoft.AspNetCore.Builder;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Lightweight host base class for internal gRPC microservices using <see cref="WebApplication.CreateSlimBuilder(string[])"/>
/// with <c>ValidateScopes = true</c> and <c>ValidateOnBuild = true</c>.
/// Disables MVC controllers, CORS, Cookie/JWT Edge Auth, ResponseCompression, ForwardedHeaders,
/// and browser OWASP headers while configuring dual HTTP/2 + HTTP/1 Kestrel listeners via <see cref="Options.HostingOptions"/>.
/// </summary>
public abstract class GrpcWorkerProgram(string[] args) : CommonProgram(args)
{
    protected sealed override bool UseControllers => false;

    protected sealed override WebApplicationBuilder CreateWebApplicationBuilder(string[] args)
        => WebApplication.CreateSlimBuilder(args);
}
