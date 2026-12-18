using System.Globalization;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.ServiceModel;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.EdgeSync.Services;

/// <summary>
/// Optional HTTP <see cref="IPermissionCatalogSyncTransport"/> posting the host's canonical
/// sorted permission catalog batch to <see cref="EdgeSecurityOptions.PermissionSyncUri"/>.
/// </summary>
public sealed class HttpPermissionCatalogSyncTransport(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<EdgeSecurityOptions> securityOptions,
    ILogger<HttpPermissionCatalogSyncTransport>? logger = null) : IPermissionCatalogSyncTransport
{
    public const string HttpClientName = "NpOn.PermissionCatalogSync";

    private readonly ILogger<HttpPermissionCatalogSyncTransport> _logger =
        logger ?? NullLogger<HttpPermissionCatalogSyncTransport>.Instance;

    public async Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        EdgeSecurityOptions opts = securityOptions.CurrentValue;
        if (string.IsNullOrWhiteSpace(opts.PermissionSyncUri) ||
            !Uri.TryCreate(opts.PermissionSyncUri, UriKind.Absolute, out Uri? syncUri))
        {
            return true;
        }

        if (opts.RequireHttpsMetadata &&
            !syncUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Permission catalog sync blocked because RequireHttpsMetadata=true and PermissionSyncUri '{SyncUri}' is not HTTPS.",
                opts.PermissionSyncUri);
            return false;
        }

        HttpClient client = httpClientFactory.CreateClient(HttpClientName);
        using HttpResponseMessage response = await client
            .PostAsJsonAsync(syncUri, batch, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Permission catalog sync to '{Uri}' failed with HTTP {StatusCode}.",
                syncUri,
                (int)response.StatusCode);
            return false;
        }

        return true;
    }
}

/// <summary>
/// Scans MVC controllers and <see cref="ServiceContractAttribute"/> gRPC services for
/// <see cref="PermissionControllerAttribute"/> + optional <see cref="PermissionRequiredAttribute"/>,
/// builds canonically sorted entries using <see cref="PermissionControllerCodeFormatter"/>
/// (honoring explicit host-agnostic <see cref="PermissionControllerAttribute.Code"/> and
/// <see cref="OperationContractAttribute.Name"/>), and computes a deterministic RFC 4122 v5 UUID
/// <c>version_id</c> from the SHA-256 content hash.
/// </summary>
public sealed class PermissionCatalogSyncService(
    IPermissionCatalogSyncTransport? transport = null,
    ILogger<PermissionCatalogSyncService>? logger = null)
{
    private const string InterServiceOnlyAttributeName = "InterServiceOnlyAttribute";

    private readonly ILogger<PermissionCatalogSyncService> _logger =
        logger ?? NullLogger<PermissionCatalogSyncService>.Instance;

    public PermissionCatalogSyncBatch BuildCatalogBatch(params Assembly[] assemblies)
        => BuildCatalogBatch(hostCodeOverride: null, assemblies);

    public PermissionCatalogSyncBatch BuildCatalogBatch(string? hostCodeOverride, params Assembly[] assemblies)
    {
        Assembly[] targetAssemblies = assemblies is { Length: > 0 }
            ? assemblies
            : Assembly.GetEntryAssembly() is { } entry
                ? [entry]
                : [];

        var entriesByCode = new Dictionary<string, PermissionCatalogEntry>(StringComparer.Ordinal);

        foreach (Assembly assembly in targetAssemblies)
        {
            if (assembly is null)
                continue;

            string hostCode = !string.IsNullOrWhiteSpace(hostCodeOverride)
                ? hostCodeOverride.Trim()
                : assembly.GetName().Name ?? "UnknownHost";

            foreach (Type type in GetLoadableTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract)
                    continue;

                bool isMvcController = IsMvcController(type);
                Type[] serviceContracts = type.GetInterfaces()
                    .Where(static i => i.GetCustomAttribute<ServiceContractAttribute>(inherit: true) is not null)
                    .ToArray();

                if (!isMvcController && serviceContracts.Length == 0)
                    continue;

                if (serviceContracts.Length > 0)
                {
                    ScanGrpcService(type, hostCode, serviceContracts, entriesByCode);
                }

                if (isMvcController)
                {
                    ScanMvcController(type, hostCode, entriesByCode);
                }
            }
        }

        List<PermissionCatalogEntry> sorted = entriesByCode.Values
            .OrderBy(static e => e.Code, StringComparer.Ordinal)
            .ToList();

        string resolvedHostCode = !string.IsNullOrWhiteSpace(hostCodeOverride)
            ? hostCodeOverride.Trim()
            : sorted.FirstOrDefault()?.HostCode
              ?? targetAssemblies.FirstOrDefault()?.GetName().Name
              ?? string.Empty;

        Guid versionId = ComputeDeterministicVersionId(sorted);

        List<PermissionCatalogEntry> stamped = sorted
            .Select(e => e with { VersionId = versionId })
            .ToList();

        return new PermissionCatalogSyncBatch
        {
            HostCode = resolvedHostCode,
            VersionId = versionId,
            Entries = stamped
        };
    }

    public static Guid ComputeDeterministicVersionId(IEnumerable<PermissionCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        PermissionCatalogEntry[] ordered = entries
            .OrderBy(static e => e.Code, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        foreach (PermissionCatalogEntry entry in ordered)
        {
            sb.Append(entry.HostCode)
                .Append('|')
                .Append(entry.Code)
                .Append('|')
                .Append(entry.Permission.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(entry.RequiredPermission.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(entry.Description ?? string.Empty)
                .Append('\n');
        }

        byte[] sha256 = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        Span<byte> uuidBytes = sha256.AsSpan(0, 16).ToArray();
        uuidBytes[6] = (byte)((uuidBytes[6] & 0x0F) | 0x50);
        uuidBytes[8] = (byte)((uuidBytes[8] & 0x3F) | 0x80);
        return new Guid(uuidBytes, bigEndian: true);
    }

    public async Task<bool> SyncOnceAsync(
        CancellationToken cancellationToken = default,
        params Assembly[] assemblies)
    {
        if (transport is null)
            return true;

        PermissionCatalogSyncBatch batch = BuildCatalogBatch(assemblies);
        if (batch.Entries.Count == 0)
            return true;

        bool ok = await transport.SyncCatalogAsync(batch, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            _logger.LogInformation(
                "Permission catalog synced for HostCode={HostCode}, VersionId={VersionId}, Count={Count}.",
                batch.HostCode,
                batch.VersionId,
                batch.Entries.Count);
        }

        return ok;
    }

    private static void ScanGrpcService(
        Type serviceType,
        string hostCode,
        Type[] serviceContracts,
        Dictionary<string, PermissionCatalogEntry> entriesByCode)
    {
        bool classSkipped = HasSkipMarker(serviceType);
        PermissionControllerAttribute? classPermCtrl =
            serviceType.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
        PermissionRequiredAttribute? classPermReq =
            serviceType.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);

        foreach (Type iface in serviceContracts)
        {
            bool ifaceSkipped = HasSkipMarker(iface);
            PermissionControllerAttribute? ifacePermCtrl =
                iface.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
            PermissionRequiredAttribute? ifacePermReq =
                iface.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);

            InterfaceMapping map = serviceType.GetInterfaceMap(iface);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                MethodInfo ifaceMethod = map.InterfaceMethods[i];
                MethodInfo targetMethod = map.TargetMethods[i];

                OperationContractAttribute? opContract = ifaceMethod.GetCustomAttribute<OperationContractAttribute>(inherit: true);
                if (opContract is null)
                    continue;

                if (HasSkipMarker(targetMethod) || HasSkipMarker(ifaceMethod))
                    continue;

                PermissionControllerAttribute? methodPermCtrl =
                    targetMethod.GetCustomAttribute<PermissionControllerAttribute>(inherit: true)
                    ?? ifaceMethod.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
                PermissionRequiredAttribute? methodPermReq =
                    targetMethod.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true)
                    ?? ifaceMethod.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);

                // Method-level [PermissionController] / [PermissionRequired] overrides class-level [AllowAnonymous]/[InterServiceOnly].
                bool hasMethodPermissionOverride = methodPermCtrl is not null || methodPermReq is not null;
                if ((classSkipped || ifaceSkipped) && !hasMethodPermissionOverride)
                    continue;

                PermissionControllerAttribute? permCtrl = methodPermCtrl ?? classPermCtrl ?? ifacePermCtrl;
                if (permCtrl is null)
                    continue;

                PermissionRequiredAttribute? permReq = methodPermReq ?? classPermReq ?? ifacePermReq;
                long requiredMask = permReq?.PermissionMask ?? 0L;

                // Reconciled rule: only catalog-sync endpoints with a non-zero permission mask or explicit logical Code.
                if (!HasCatalogablePermissionPolicy(permCtrl, requiredMask))
                    continue;

                string operationName = PermissionControllerCodeFormatter.ResolveGrpcOperationName(
                    opContract.Name,
                    targetMethod,
                    ifaceMethod);

                string code = PermissionControllerCodeFormatter.Format(
                    permCtrl,
                    hostCode,
                    PermissionControllerCodeFormatter.FormatControllerOrServiceName(serviceType),
                    operationName);

                entriesByCode[code] = new PermissionCatalogEntry
                {
                    HostCode = hostCode,
                    Code = code,
                    Permission = permCtrl.PermissionMask,
                    RequiredPermission = requiredMask,
                    Description = permReq?.Description
                };
            }
        }
    }

    private static void ScanMvcController(
        Type controllerType,
        string hostCode,
        Dictionary<string, PermissionCatalogEntry> entriesByCode)
    {
        bool classSkipped = HasSkipMarker(controllerType);
        PermissionControllerAttribute? classPermCtrl =
            controllerType.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
        PermissionRequiredAttribute? classPermReq =
            controllerType.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);
        string controllerSegment = PermissionControllerCodeFormatter.FormatControllerOrServiceName(controllerType);

        foreach (MethodInfo method in controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName)
                continue;

            if (method.DeclaringType == typeof(object) ||
                method.DeclaringType == typeof(ControllerBase) ||
                method.DeclaringType == typeof(Controller))
            {
                continue;
            }

            if (method.GetCustomAttribute<NonActionAttribute>(inherit: true) is not null)
                continue;

            if (HasSkipMarker(method))
                continue;

            PermissionControllerAttribute? methodPermCtrl =
                method.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
            PermissionRequiredAttribute? methodPermReq =
                method.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);

            if (classSkipped && methodPermCtrl is null && methodPermReq is null)
                continue;

            PermissionControllerAttribute? permCtrl = methodPermCtrl ?? classPermCtrl;
            if (permCtrl is null)
                continue;

            PermissionRequiredAttribute? permReq = methodPermReq ?? classPermReq;
            long requiredMask = permReq?.PermissionMask ?? 0L;

            if (!HasCatalogablePermissionPolicy(permCtrl, requiredMask))
                continue;

            string actionName = method.GetCustomAttribute<ActionNameAttribute>(inherit: true)?.Name ?? method.Name;
            string code = PermissionControllerCodeFormatter.Format(permCtrl, hostCode, controllerSegment, actionName);

            entriesByCode[code] = new PermissionCatalogEntry
            {
                HostCode = hostCode,
                Code = code,
                Permission = permCtrl.PermissionMask,
                RequiredPermission = requiredMask,
                Description = permReq?.Description
            };
        }
    }

    private static bool HasCatalogablePermissionPolicy(PermissionControllerAttribute permCtrl, long requiredMask)
        => permCtrl.PermissionMask != 0L || requiredMask != 0L || !string.IsNullOrWhiteSpace(permCtrl.Code);

    private static bool IsMvcController(Type type) =>
        typeof(ControllerBase).IsAssignableFrom(type) ||
        type.GetCustomAttribute<ControllerAttribute>(inherit: true) is not null ||
        type.GetCustomAttribute<ApiControllerAttribute>(inherit: true) is not null;

    private static bool HasSkipMarker(MemberInfo member) =>
        member.GetCustomAttributes(inherit: true)
            .Any(static a => a is IAllowAnonymous ||
                             string.Equals(a.GetType().Name, InterServiceOnlyAttributeName, StringComparison.Ordinal));

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(static t => t is not null)!;
        }
    }
}

/// <summary>
/// Non-blocking startup background service that publishes the host's sorted content-hash
/// permission catalog using bounded exponential backoff (<c>2s..30s</c>).
/// </summary>
public sealed class PermissionCatalogSyncHostedService(
    PermissionCatalogSyncService syncService,
    ILogger<PermissionCatalogSyncHostedService>? logger = null) : BackgroundService
{
    private readonly ILogger<PermissionCatalogSyncHostedService> _logger =
        logger ?? NullLogger<PermissionCatalogSyncHostedService>.Instance;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int delaySeconds = 2;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await syncService.SyncOnceAsync(stoppingToken).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Permission catalog sync attempt failed; retrying in {DelaySeconds}s.",
                    delaySeconds);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            delaySeconds = Math.Min(delaySeconds * 2, 30);
        }
    }
}
