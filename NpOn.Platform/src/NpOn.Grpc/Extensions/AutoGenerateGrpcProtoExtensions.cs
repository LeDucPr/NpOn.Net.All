using System.Diagnostics;
using System.Reflection;
using System.ServiceModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Options;
using ProtoBuf.Grpc.Reflection;

namespace NpOn.Grpc.Extensions;

/// <summary>
/// Exports Code-First protobuf-net.Grpc contracts as standalone .proto schema files during development.
/// </summary>
public static partial class AutoGenerateGrpcProtoExtensions
{
    public static void ExportStandaloneProtoFileOnDev(this IApplicationBuilder app, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(assembly);
        app.ExportStandaloneProtoFileOnDev([assembly]);
    }

    public static void ExportStandaloneProtoFileOnDev(this IApplicationBuilder app, params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(assemblies);

        IOptions<NpOnGrpcOptions>? grpcOpts = app.ApplicationServices.GetService<IOptions<NpOnGrpcOptions>>();
        GrpcProtoExportOptions protoOpts = grpcOpts?.Value.ProtoExport ?? new GrpcProtoExportOptions();
        if (!protoOpts.Enabled)
            return;

        IHostEnvironment? env = app.ApplicationServices.GetService<IHostEnvironment>();
        if (env?.IsDevelopment() != true && !protoOpts.AllowOutsideDevelopment)
            return;

        ILogger? logger = ResolveLogger(app);
        string configuredOutputPath = string.IsNullOrWhiteSpace(protoOpts.OutputPath)
            ? "proto"
            : protoOpts.OutputPath.Trim();
        string protoRootPath = Path.IsPathRooted(configuredOutputPath)
            ? configuredOutputPath
            : Path.Combine(Directory.GetCurrentDirectory(), configuredOutputPath);

        try
        {
            IReadOnlyList<string> exportedFiles = ExportStandaloneProtoFiles(protoRootPath, logger, assemblies);
            if (exportedFiles.Count == 0)
            {
                LogInformation(logger, "[Proto Export] No ServiceContract interfaces found.");
            }
        }
        catch (Exception ex)
        {
            LogError(logger, ex, "[Proto Export] Critical error during export: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Exports standalone Google Proto3 schema files (zero BCL dependencies, snake_case fields)
    /// for all Code-First <see cref="ServiceContractAttribute"/> interfaces declared in or implemented by the supplied assemblies.
    /// </summary>
    public static IReadOnlyList<string> ExportStandaloneProtoFiles(
        string outputRootPath,
        params Assembly[] assemblies) =>
        ExportStandaloneProtoFiles(outputRootPath, logger: null, assemblies);

    /// <summary>
    /// Generates a standalone Google Proto3 schema string from a Code-First <see cref="ServiceContractAttribute"/> interface.
    /// </summary>
    public static string GenerateStandaloneProtoSchema(Type serviceContractType)
    {
        ArgumentNullException.ThrowIfNull(serviceContractType);
        var generator = new SchemaGenerator();
        string rawSchema = generator.GetSchema(serviceContractType);
        return SanitizeSchemaForUniversalCompatibility(rawSchema);
    }

    /// <summary>
    /// Discovers all distinct <see cref="ServiceContractAttribute"/> interfaces declared in or implemented by types in the given assemblies.
    /// </summary>
    public static IReadOnlyList<Type> DiscoverServiceContracts(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        var discovered = new HashSet<Type>();

        foreach (Assembly assembly in assemblies)
        {
            if (assembly == null)
                continue;

            foreach (Type type in GetLoadableTypes(assembly))
            {
                if (type.IsInterface && HasServiceContractAttribute(type))
                {
                    discovered.Add(type);
                    continue;
                }

                if (type.IsClass && !type.IsAbstract)
                {
                    foreach (Type iface in type.GetInterfaces())
                    {
                        if (HasServiceContractAttribute(iface))
                            discovered.Add(iface);
                    }
                }
            }
        }

        return discovered
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<string> ExportStandaloneProtoFiles(
        string protoRootPath,
        ILogger? logger,
        params Assembly[] assemblies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protoRootPath);
        ArgumentNullException.ThrowIfNull(assemblies);

        if (Directory.Exists(protoRootPath))
            Directory.Delete(protoRootPath, true);

        Directory.CreateDirectory(protoRootPath);

        IReadOnlyList<Type> contractTypes = DiscoverServiceContracts(assemblies);
        if (contractTypes.Count == 0)
            return [];

        var generator = new SchemaGenerator();
        var exportedFiles = new List<string>(contractTypes.Count);

        foreach (Type type in contractTypes)
        {
            try
            {
                string rawSchema = generator.GetSchema(type);
                string sanitizedSchema = SanitizeSchemaForUniversalCompatibility(rawSchema);
                string targetFolder = ResolveProtoFolderPath(type, sanitizedSchema, protoRootPath);

                if (!Directory.Exists(targetFolder))
                    Directory.CreateDirectory(targetFolder);

                string filePath = Path.Combine(targetFolder, $"{type.Name}.proto");
                string normalizedSchema = sanitizedSchema.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                File.WriteAllText(filePath, normalizedSchema, Utf8NoBom);
                exportedFiles.Add(filePath);

                LogInformation(logger, "[Proto Export] Successfully generated: {FilePath}", filePath);
            }
            catch (Exception ex)
            {
                LogError(logger, ex, "[Proto Export] Failed to generate schema for {TypeName}: {Message}", type.Name, ex.Message);
            }
        }

        exportedFiles.Sort(StringComparer.Ordinal);
        return exportedFiles;
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static bool HasServiceContractAttribute(Type type) =>
        type.GetCustomAttributes(inherit: true)
            .Any(a => a.GetType().Name.EndsWith(nameof(ServiceContractAttribute), StringComparison.Ordinal));

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null)!;
        }
    }

    private static ILogger? ResolveLogger(IApplicationBuilder app) =>
        app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger(nameof(AutoGenerateGrpcProtoExtensions));

    private static void LogInformation(ILogger? logger, string message, params object?[] args)
    {
        if (logger != null)
        {
            logger.LogInformation(message, args);
            return;
        }

        Trace.TraceInformation(message);
    }

    private static void LogError(ILogger? logger, Exception ex, string message, params object?[] args)
    {
        if (logger != null)
        {
            logger.LogError(ex, message, args);
            return;
        }

        Trace.TraceError($"{message} | {ex}");
    }

    public static string SanitizeSchemaForUniversalCompatibility(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            return schema;

        schema = schema.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        schema = ImportLineRegex().Replace(schema, string.Empty);
        schema = BclDateTimeRegex().Replace(schema, "string");
        schema = BclGuidRegex().Replace(schema, "string");
        schema = BclDecimalRegex().Replace(schema, "string");
        schema = BclTimeSpanRegex().Replace(schema, "string");
        schema = BclNetObjectProxyRegex().Replace(schema, "bytes");

        schema = DefaultCommentRegex().Replace(schema, string.Empty);
        schema = Proto3EnumCommentRegex().Replace(schema, string.Empty);
        schema = FlagsCommentRegex().Replace(schema, string.Empty);
        schema = HeaderCommentRegex().Replace(schema, string.Empty);

        schema = PackageLineRegex().Replace(schema, match =>
            $"package {match.Groups[1].Value.ToLowerInvariant()};");

        schema = ProtoFieldRegex().Replace(schema, match =>
        {
            string repeatedKeyword = match.Groups[1].Value;
            string type = match.Groups[2].Value.Trim();
            string fieldName = match.Groups[3].Value;
            string number = match.Groups[4].Value;
            string snakeCaseName = CamelToSnakeRegex().Replace(fieldName, "$1_$2").ToLowerInvariant();
            return $"  {repeatedKeyword}{type} {snakeCaseName} = {number};";
        });

        schema = ProtoEnumValueRegex().Replace(schema, match =>
        {
            string enumName = match.Groups[1].Value;
            string number = match.Groups[2].Value;
            string upperSnakeName = CamelToSnakeRegex().Replace(enumName, "$1_$2").ToUpperInvariant();
            return $"  {upperSnakeName} = {number};";
        });

        schema = MultiBlankLineRegex().Replace(schema, "\n\n");
        return schema.Trim();
    }

    private static string ResolveProtoFolderPath(Type type, string schema, string protoRootPath)
    {
        Match packageMatch = PackageLineRegex().Match(schema);
        if (packageMatch.Success)
        {
            string packageName = packageMatch.Groups[1].Value;
            return Path.Combine(protoRootPath, packageName.Replace('.', Path.DirectorySeparatorChar));
        }

        string nameSpace = type.Namespace ?? string.Empty;
        string subFolder = "Contracts";
        string[] segments = nameSpace.Split('.');
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            string segment = segments[i];
            if (segment.Contains("Controllers", StringComparison.Ordinal) ||
                segment.Contains("MicroServices", StringComparison.Ordinal) ||
                segment.Contains("Services", StringComparison.Ordinal) ||
                segment.Contains("Contracts", StringComparison.Ordinal))
            {
                subFolder = segment;
                break;
            }
        }

        return Path.Combine(protoRootPath, subFolder, type.Name);
    }

    [GeneratedRegex(@"^\s*import\s+""[^""]+"";\s*", RegexOptions.Multiline)]
    private static partial Regex ImportLineRegex();

    [GeneratedRegex(@"(\.)?bcl\.DateTime\b", RegexOptions.IgnoreCase)]
    private static partial Regex BclDateTimeRegex();

    [GeneratedRegex(@"(\.)?bcl\.Guid\b", RegexOptions.IgnoreCase)]
    private static partial Regex BclGuidRegex();

    [GeneratedRegex(@"(\.)?bcl\.Decimal\b", RegexOptions.IgnoreCase)]
    private static partial Regex BclDecimalRegex();

    [GeneratedRegex(@"(\.)?bcl\.TimeSpan\b", RegexOptions.IgnoreCase)]
    private static partial Regex BclTimeSpanRegex();

    [GeneratedRegex(@"(\.)?bcl\.NetObjectProxy\b", RegexOptions.IgnoreCase)]
    private static partial Regex BclNetObjectProxyRegex();

    [GeneratedRegex(@"\s*//\s*default value could not be applied[^\n]*")]
    private static partial Regex DefaultCommentRegex();

    [GeneratedRegex(@"\s*//\s*proto3 requires a zero value[^\n]*")]
    private static partial Regex Proto3EnumCommentRegex();

    [GeneratedRegex(@"\s*//\s*this is a composite/flags enumeration[^\n]*")]
    private static partial Regex FlagsCommentRegex();

    [GeneratedRegex(@"^\s*//\s*schema for protobuf-net[^\n]*", RegexOptions.Multiline)]
    private static partial Regex HeaderCommentRegex();

    [GeneratedRegex(@"^\s*package\s+([a-zA-Z0-9_.]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex PackageLineRegex();

    [GeneratedRegex(@"^\s*(repeated\s+)?([a-zA-Z0-9_]+)\s+([A-Z][a-zA-Z0-9_]*)\s*=\s*(\d+)\s*;", RegexOptions.Multiline)]
    private static partial Regex ProtoFieldRegex();

    [GeneratedRegex(@"^\s+([A-Z][a-zA-Z0-9_]*)\s*=\s*(\d+)\s*;", RegexOptions.Multiline)]
    private static partial Regex ProtoEnumValueRegex();

    [GeneratedRegex(@"([a-z0-9])([A-Z])")]
    private static partial Regex CamelToSnakeRegex();

    [GeneratedRegex(@"\n\s*\n\s*\n+")]
    private static partial Regex MultiBlankLineRegex();
}
