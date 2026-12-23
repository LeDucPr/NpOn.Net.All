using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using NpOn.Grpc.Extensions;

namespace NpOn.ProtoExporter;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static int Main(string[] args)
    {
        if (!TryParseArgs(args, out string outDir, out string? version, out bool checkMode, out string? parseError))
        {
            Console.Error.WriteLine($"[ProtoExporter] {parseError}");
            Console.Error.WriteLine("Usage: NpOn.ProtoExporter [--out <dir>] [--version <ver>] [--check]");
            return 2;
        }

        string fullOutDir = Path.GetFullPath(outDir);
        string resolvedVersion = string.IsNullOrWhiteSpace(version)
            ? typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "3.0.0"
            : version.Trim();

        Assembly[] assemblies =
        [
            typeof(IAccountGrpcController).Assembly,
            typeof(IAuthenticationService).Assembly,
            typeof(ITrackerLogService).Assembly
        ];

        var sw = Stopwatch.StartNew();
        IReadOnlyList<string> exportedFiles = AutoGenerateGrpcProtoExtensions.ExportStandaloneProtoFiles(
            fullOutDir,
            assemblies);
        sw.Stop();

        if (checkMode && exportedFiles.Count == 0)
        {
            Console.Error.WriteLine("[ProtoExporter] Check failed: 0 ServiceContract .proto files were exported.");
            return 1;
        }

        var manifestFiles = new List<ProtoManifestFileEntry>(exportedFiles.Count);
        long totalBytes = 0;

        foreach (string filePath in exportedFiles)
        {
            byte[] contentBytes = File.ReadAllBytes(filePath);
            totalBytes += contentBytes.Length;

            string relativePath = Path.GetRelativePath(fullOutDir, filePath).Replace('\\', '/');
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(contentBytes));

            manifestFiles.Add(new ProtoManifestFileEntry(relativePath, sha256, contentBytes.Length));
        }

        manifestFiles.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));

        var manifest = new ProtoManifest(
            Version: resolvedVersion,
            GeneratedUtc: DateTimeOffset.UtcNow.ToString("O"),
            Count: manifestFiles.Count,
            Files: manifestFiles);

        string manifestPath = Path.Combine(fullOutDir, "proto-manifest.json");
        string manifestJson = JsonSerializer.Serialize(manifest, JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        File.WriteAllText(manifestPath, manifestJson, Utf8NoBom);

        double totalKb = totalBytes / 1024.0;
        Console.WriteLine(
            $"[ProtoExporter] Exported {manifestFiles.Count} .proto file(s) ({totalBytes} bytes / {totalKb:F2} KB) in {sw.Elapsed.TotalMilliseconds:F2} ms -> {fullOutDir}");
        foreach (ProtoManifestFileEntry entry in manifestFiles)
        {
            Console.WriteLine($"  - {entry.RelativePath} ({entry.Bytes} bytes, sha256:{entry.Sha256[..12]}...)");
        }

        Console.WriteLine($"[ProtoExporter] Manifest written: {manifestPath}");
        return 0;
    }

    private static bool TryParseArgs(
        string[] args,
        out string outDir,
        out string? version,
        out bool checkMode,
        out string? error)
    {
        outDir = ".npon/protos";
        version = null;
        checkMode = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--out":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error = "Missing value for --out.";
                        return false;
                    }
                    outDir = args[++i];
                    break;

                case "--version":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error = "Missing value for --version.";
                        return false;
                    }
                    version = args[++i];
                    break;

                case "--check":
                    checkMode = true;
                    break;

                default:
                    error = $"Unknown argument: '{arg}'.";
                    return false;
            }
        }

        return true;
    }

    private sealed record ProtoManifest(
        string Version,
        string GeneratedUtc,
        int Count,
        IReadOnlyList<ProtoManifestFileEntry> Files);

    private sealed record ProtoManifestFileEntry(
        string RelativePath,
        string Sha256,
        long Bytes);
}
