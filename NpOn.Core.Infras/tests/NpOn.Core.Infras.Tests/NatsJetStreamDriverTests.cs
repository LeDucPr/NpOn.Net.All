using System.Text;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.NatsExtCm.Commands;
using Common.Infrastructures.NpOn.NatsExtCm.Connections;
using Common.Infrastructures.NpOn.NatsExtCm.Results;
using NATS.Client.Core;
using Xunit;
using NpOnNatsValidator = Common.Infrastructures.NpOn.NatsExtCm.Results.NatsSubjectValidator;

namespace NpOn.Core.Infras.Tests;

public class NatsJetStreamDriverTests
{
    [Fact]
    public void Nats_EnumAndConnectOptions_TlsNKeyCredsReconnect_ShouldBuildNatsOpts()
    {
        Assert.True(EDb.Nats.IsValid());

        var defaultOpt = new NatsConnectOptions();
        Assert.True(defaultOpt.IsConnectValid());

        var emptyOpt = new NatsConnectOptions().SetUrl("");
        Assert.False(emptyOpt.IsConnectValid());

        var badSchemeOpt = new NatsConnectOptions().SetUrl("http://127.0.0.1:4222");
        Assert.False(badSchemeOpt.IsConnectValid());

        var opt = new NatsConnectOptions()
            .SetUrl("tls://nats.aiot.internal:4222")
            .SetClientName("npon-telemetry-worker")
            .SetTls(true)
            .SetNKey("UDX25555555555555555555555555555555555555555555555555555", "SUACSSL3HQTYBFSKCETQ4374J6P5A5E2B7X4L2R7H4J6P5A5E2B7X4L2R7")
            .SetReconnectPolicy(maxReconnectAttempts: 25, reconnectWaitSeconds: 3, connectTimeoutSeconds: 8);

        Assert.True(opt.IsConnectValid());
        var natsOpts = opt.BuildNatsOpts();
        Assert.Equal("tls://nats.aiot.internal:4222", natsOpts.Url);
        Assert.Equal("npon-telemetry-worker", natsOpts.Name);
        Assert.Equal(TlsMode.Require, natsOpts.TlsOpts.Mode);
        Assert.Equal(25, natsOpts.MaxReconnectRetry);
        Assert.Equal(TimeSpan.FromSeconds(3), natsOpts.ReconnectWaitMin);
        Assert.Equal(TimeSpan.FromSeconds(8), natsOpts.ConnectTimeout);
    }

    [Fact]
    public void Nats_SubjectValidator_ShouldValidatePublishFiltersAndWildcardMatching()
    {
        Assert.True(NpOnNatsValidator.IsValidPublishSubject("aiot.icu.bed01.ecg"));
        Assert.False(NpOnNatsValidator.IsValidPublishSubject(""));
        Assert.False(NpOnNatsValidator.IsValidPublishSubject("aiot.icu.*"));
        Assert.False(NpOnNatsValidator.IsValidPublishSubject("aiot.icu.>"));
        Assert.False(NpOnNatsValidator.IsValidPublishSubject("aiot..ecg"));
        Assert.False(NpOnNatsValidator.IsValidPublishSubject("aiot.icu bed01"));

        Assert.True(NpOnNatsValidator.IsValidSubjectFilter("aiot.*.bed01.ecg"));
        Assert.True(NpOnNatsValidator.IsValidSubjectFilter("aiot.icu.>"));
        Assert.True(NpOnNatsValidator.IsValidSubjectFilter(">"));
        Assert.False(NpOnNatsValidator.IsValidSubjectFilter("aiot.>.ecg"));
        Assert.False(NpOnNatsValidator.IsValidSubjectFilter("aiot.ic*.ecg"));

        Assert.True(NpOnNatsValidator.MatchesFilter("aiot.icu.bed01.ecg", "aiot.*.bed01.*"));
        Assert.True(NpOnNatsValidator.MatchesFilter("aiot.icu.bed01.ecg", "aiot.icu.>"));
        Assert.False(NpOnNatsValidator.MatchesFilter("aiot.er.bed01.ecg", "aiot.icu.>"));
    }

    [Fact]
    public void Nats_JetStreamCommands_StreamKvObjectStore_ShouldConstructCleanly()
    {
        var pubCmd = NatsJetStreamCommand.CreatePublish(
            "aiot.telemetry.vitals",
            Encoding.UTF8.GetBytes("""{"hr":72}"""),
            new Dictionary<string, string> { ["Nats-Msg-Id"] = "msg-001" });
        IMessagingCommand msgCmd = pubCmd;
        Assert.Equal(ENatsOperation.Publish, pubCmd.Operation);
        Assert.True(pubCmd.IsValidCommandText);
        Assert.Equal("aiot.telemetry.vitals", msgCmd.Topic);
        Assert.False(msgCmd.Payload.IsEmpty);

        var streamCmd = NatsJetStreamCommand.CreateStreamConfig(
            "AIOT_TELEMETRY",
            ["aiot.telemetry.>"],
            ENatsRetentionPolicy.WorkQueue);
        Assert.Equal(ENatsOperation.StreamConfig, streamCmd.Operation);
        Assert.Equal("AIOT_TELEMETRY", streamCmd.StreamSpec!.StreamName);
        Assert.Equal(ENatsRetentionPolicy.WorkQueue, streamCmd.StreamSpec.Retention);

        var kvPut = NatsJetStreamCommand.CreateKvPut("DEVICE_SHADOWS", "dev-01", Encoding.UTF8.GetBytes("{\"online\":true}"));
        Assert.Equal(ENatsOperation.KvPut, kvPut.Operation);
        Assert.Equal("DEVICE_SHADOWS", kvPut.BucketName);
        Assert.Equal("dev-01", kvPut.Key);

        var kvGet = NatsJetStreamCommand.CreateKvGet("DEVICE_SHADOWS", "dev-01");
        Assert.Equal(ENatsOperation.KvGet, kvGet.Operation);

        var objPut = NatsJetStreamCommand.CreateObjectStorePut("FIRMWARE_BLOBS", "fw-2.1.bin", [0x01, 0x02, 0x03]);
        Assert.Equal(ENatsOperation.ObjectStorePut, objPut.Operation);

        var objGet = NatsJetStreamCommand.CreateObjectStoreGet("FIRMWARE_BLOBS", "fw-2.1.bin");
        Assert.Equal(ENatsOperation.ObjectStoreGet, objGet.Operation);
    }

    [Fact]
    public async Task Nats_WrapperResultAndDisconnectedDriver_ShouldBehaveCleanly()
    {
        var payload = Encoding.UTF8.GetBytes("ack-ok");
        var res = new NatsWrapperResult(
        [
            new NatsMessageRecord
            {
                Subject = "aiot.telemetry.vitals",
                Stream = "AIOT_TELEMETRY",
                Sequence = 42UL,
                Key = "dev-01",
                Payload = payload,
                Duplicate = false
            }
        ]);

        Assert.True(res.Status);
        Assert.Single(res.Records);
        Assert.Equal(1, res.Count);
        Assert.Equal(payload, res.Payload);
        var rec = res.Records[0];
        Assert.Equal("aiot.telemetry.vitals", rec.Subject);
        Assert.Equal("AIOT_TELEMETRY", rec.Stream);
        Assert.Equal(42UL, rec.Sequence);

        var failRes = NatsWrapperResult.Fail(EDbError.NatsExecute);
        Assert.False(failRes.Status);

        var opt = new NatsConnectOptions().SetUrl("nats://127.0.0.1:4222");
        await using var driver = new NatsDriver(opt);
        var execRes = await driver.Execute(NatsJetStreamCommand.CreatePublish("aiot.test", payload));
        Assert.False(execRes.Status);
    }
}
