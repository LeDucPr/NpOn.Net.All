using System.Diagnostics;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.ServiceModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using Xunit.Abstractions;

namespace NpOn.Platform.Tests;

public sealed class GrpcProtoExportOptionsTests(ITestOutputHelper output)
{
    [Fact]
    public void ExportStandaloneProtoFileOnDev_WhenDisabled_SkipsExportEvenInDevelopment()
    {
        string tempDir = CreateTempDir();
        try
        {
            string outDir = Path.Combine(tempDir, "proto");
            IApplicationBuilder app = BuildApp(
                Environments.Development,
                new GrpcProtoExportOptions
                {
                    Enabled = false,
                    OutputPath = outDir,
                    AllowOutsideDevelopment = true
                });

            app.ExportStandaloneProtoFileOnDev(typeof(IProtoExportOptionsSampleContract).Assembly);

            Assert.False(Directory.Exists(outDir));
        }
        finally
        {
            DeleteIfExists(tempDir);
        }
    }

    [Fact]
    public void ExportStandaloneProtoFileOnDev_WhenProductionAndDisallowed_SkipsExportEvenWhenEnabled()
    {
        string tempDir = CreateTempDir();
        try
        {
            string outDir = Path.Combine(tempDir, "proto");
            IApplicationBuilder app = BuildApp(
                Environments.Production,
                new GrpcProtoExportOptions
                {
                    Enabled = true,
                    OutputPath = outDir,
                    AllowOutsideDevelopment = false
                });

            app.ExportStandaloneProtoFileOnDev(typeof(IProtoExportOptionsSampleContract).Assembly);

            Assert.False(Directory.Exists(outDir));
        }
        finally
        {
            DeleteIfExists(tempDir);
        }
    }

    [Fact]
    public void ExportStandaloneProtoFileOnDev_WhenProductionAndAllowedWithCustomOutputPath_ExportsWithLfEndings()
    {
        string tempDir = CreateTempDir();
        try
        {
            string customOutDir = Path.Combine(tempDir, "custom-protos");
            IApplicationBuilder app = BuildApp(
                Environments.Production,
                new GrpcProtoExportOptions
                {
                    Enabled = true,
                    OutputPath = customOutDir,
                    AllowOutsideDevelopment = true
                });

            var sw = Stopwatch.StartNew();
            app.ExportStandaloneProtoFileOnDev(typeof(IProtoExportOptionsSampleContract).Assembly);
            sw.Stop();

            Assert.True(Directory.Exists(customOutDir));
            string[] protoFiles = Directory.GetFiles(customOutDir, "*.proto", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            string? samplePath = protoFiles.FirstOrDefault(
                p => string.Equals(Path.GetFileName(p), $"{nameof(IProtoExportOptionsSampleContract)}.proto", StringComparison.Ordinal));
            Assert.NotNull(samplePath);

            long totalBytes = 0;
            foreach (string file in protoFiles)
            {
                string content = File.ReadAllText(file);
                Assert.DoesNotContain("\r", content, StringComparison.Ordinal);
                Assert.Contains("syntax = \"proto3\";", content, StringComparison.Ordinal);
                totalBytes += new FileInfo(file).Length;
            }

            output.WriteLine(
                $"Exported {protoFiles.Length} proto file(s), {totalBytes} bytes in {sw.Elapsed.TotalMilliseconds:F2} ms.");
        }
        finally
        {
            DeleteIfExists(tempDir);
        }
    }

    [Fact]
    public void ExportStandaloneProtoFiles_RepeatedRuns_AreDeterministic()
    {
        string tempDirA = CreateTempDir();
        string tempDirB = CreateTempDir();
        try
        {
            var swA = Stopwatch.StartNew();
            IReadOnlyList<string> runA = AutoGenerateGrpcProtoExtensions.ExportStandaloneProtoFiles(
                tempDirA,
                typeof(IProtoExportOptionsSampleContract).Assembly);
            swA.Stop();

            var swB = Stopwatch.StartNew();
            IReadOnlyList<string> runB = AutoGenerateGrpcProtoExtensions.ExportStandaloneProtoFiles(
                tempDirB,
                typeof(IProtoExportOptionsSampleContract).Assembly);
            swB.Stop();

            Assert.NotEmpty(runA);
            Assert.Equal(runA.Count, runB.Count);

            string[] relA = runA.Select(p => Path.GetRelativePath(tempDirA, p).Replace('\\', '/')).ToArray();
            string[] relB = runB.Select(p => Path.GetRelativePath(tempDirB, p).Replace('\\', '/')).ToArray();
            Assert.Equal(relA, relA.OrderBy(p => p, StringComparer.Ordinal).ToArray());
            Assert.Equal(relA, relB);

            long totalBytes = 0;
            for (int i = 0; i < runA.Count; i++)
            {
                byte[] bytesA = File.ReadAllBytes(runA[i]);
                byte[] bytesB = File.ReadAllBytes(runB[i]);
                totalBytes += bytesA.Length;

                Assert.Equal(SHA256.HashData(bytesA), SHA256.HashData(bytesB));
                Assert.DoesNotContain((byte)'\r', bytesA);
            }

            output.WriteLine(
                $"Determinism verified across {runA.Count} file(s), {totalBytes} bytes (runA={swA.Elapsed.TotalMilliseconds:F2} ms, runB={swB.Elapsed.TotalMilliseconds:F2} ms).");
        }
        finally
        {
            DeleteIfExists(tempDirA);
            DeleteIfExists(tempDirB);
        }
    }

    [Fact]
    public void NpOnGrpcOptions_DefaultProtoExport_IsProductionSafe()
    {
        var opts = new NpOnGrpcOptions();
        Assert.NotNull(opts.ProtoExport);
        Assert.True(opts.ProtoExport.Enabled);
        Assert.Equal("proto", opts.ProtoExport.OutputPath);
        Assert.False(opts.ProtoExport.AllowOutsideDevelopment);
    }

    private static IApplicationBuilder BuildApp(string environmentName, GrpcProtoExportOptions protoExportOptions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment(environmentName));
        services.Configure<NpOnGrpcOptions>(options =>
        {
            options.ProtoExport = protoExportOptions;
        });

        ServiceProvider provider = services.BuildServiceProvider();
        return new ApplicationBuilder(provider);
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"npon_proto_opts_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteIfExists(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "NpOn.Platform.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [ServiceContract]
    public interface IProtoExportOptionsSampleContract
    {
        [OperationContract]
        ValueTask<ProtoExportSampleResponse> PingAsync(ProtoExportSampleRequest request);
    }

    [DataContract]
    public sealed class ProtoExportSampleRequest
    {
        [DataMember(Order = 1)]
        public string MessageText { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class ProtoExportSampleResponse
    {
        [DataMember(Order = 1)]
        public string EchoText { get; set; } = string.Empty;
    }
}
