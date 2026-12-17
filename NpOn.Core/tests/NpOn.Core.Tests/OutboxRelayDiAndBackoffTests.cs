using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace NpOn.Core.Tests;

public sealed class OutboxRelayDiAndBackoffTests
{
    private sealed class FakePublisherDependency
    {
        public string Tag { get; } = "AccountEdgeAuthPublisher";
    }

    private sealed class InMemoryOutboxStore : ISagaOutboxStore
    {
        private readonly Queue<SagaOutboxRecord> _pending = new();

        public List<long> PublishedIds { get; } = [];
        public List<(long OutboxId, int NextRetryCount, string Error)> TransientFailures { get; } = [];
        public List<(long OutboxId, int NextRetryCount, string Error)> DeadLetters { get; } = [];

        public void Enqueue(SagaOutboxRecord record) => _pending.Enqueue(record);

        public Task<int> RecoverStaleClaimsAsync(int staleSeconds, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<IReadOnlyList<SagaOutboxRecord>> ClaimPendingBatchAsync(
            int batchSize,
            CancellationToken cancellationToken = default)
        {
            var batch = new List<SagaOutboxRecord>();
            while (batch.Count < batchSize && _pending.Count > 0)
            {
                batch.Add(_pending.Dequeue());
            }
            return Task.FromResult<IReadOnlyList<SagaOutboxRecord>>(batch);
        }

        public Task<IReadOnlyList<SagaOutboxRecord>> DrainPendingDlqAsync(
            int batchSize,
            Func<SagaOutboxRecord, CancellationToken, Task<bool>> dlqPublisher,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SagaOutboxRecord>>([]);

        public Task MarkPublishedAsync(long outboxId, CancellationToken cancellationToken = default)
        {
            PublishedIds.Add(outboxId);
            return Task.CompletedTask;
        }

        public Task MarkTransientFailureAsync(
            long outboxId,
            int nextRetryCount,
            string errorMessage,
            CancellationToken cancellationToken = default)
        {
            TransientFailures.Add((outboxId, nextRetryCount, errorMessage));
            return Task.CompletedTask;
        }

        public Task MarkDeadLetterAsync(
            long outboxId,
            int nextRetryCount,
            string errorMessage,
            CancellationToken cancellationToken = default)
        {
            DeadLetters.Add((outboxId, nextRetryCount, errorMessage));
            return Task.CompletedTask;
        }

        public Task MarkPendingDlqAsync(
            long outboxId,
            int nextRetryCount,
            string errorMessage,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ReleaseCausalFollowerAsync(long outboxId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingOutboxTransport : ISagaOutboxTransport
    {
        private readonly int _failSessionCount;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private int _sessionAttempts;
        private readonly TaskCompletionSource _enoughCallsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _signalAfterCalls;

        public RecordingOutboxTransport(int failSessionCount = 0, int signalAfterCalls = int.MaxValue)
        {
            _failSessionCount = failSessionCount;
            _signalAfterCalls = signalAfterCalls;
        }

        public List<long> SessionCallElapsedMs { get; } = [];
        public List<SagaOutboxRecord> PublishedFallbackRecords { get; } = [];
        public Task EnoughCallsReached => _enoughCallsTcs.Task;

        public event Func<string?, long?, string, Task>? MessageReturnedAsync
        {
            add { }
            remove { }
        }

        public event Func<Task>? ReconnectedAsync
        {
            add { }
            remove { }
        }

        public Task<IAsyncDisposable?> BeginBatchSessionAsync(
            SagaOutboxRelayOptions options,
            CancellationToken cancellationToken = default)
        {
            int attempt = Interlocked.Increment(ref _sessionAttempts);
            lock (SessionCallElapsedMs)
            {
                SessionCallElapsedMs.Add(_stopwatch.ElapsedMilliseconds);
                if (attempt >= _signalAfterCalls)
                {
                    _enoughCallsTcs.TrySetResult();
                }
            }

            if (attempt <= _failSessionCount)
            {
                throw new InvalidOperationException($"Simulated BrokerUnavailable at attempt {attempt}");
            }

            return Task.FromResult<IAsyncDisposable?>(null);
        }

        public Task EnsureTopologyAsync(SagaOutboxRelayOptions options, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishAsync(
            SagaOutboxRecord record,
            SagaOutboxRelayOptions options,
            string? traceId,
            string? correlationId,
            CancellationToken cancellationToken = default)
        {
            PublishedFallbackRecords.Add(record);
            return Task.CompletedTask;
        }

        public Task<bool> TryPublishToDlqAsync(
            SagaOutboxRecord record,
            SagaOutboxRelayOptions options,
            string? traceId,
            string? correlationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    [Fact]
    public async Task EnsureOutboxRelayWorkerRegistered_WithAddOptionsConfigureIServiceProvider_ShouldShareSameSingletonAndInvokeCustomPublisher()
    {
        var store = new InMemoryOutboxStore();
        var transport = new RecordingOutboxTransport();
        var record = new SagaOutboxRecord
        {
            OutboxId = 101,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = "acc-1",
            KeyHash = 42,
            EventType = "PermissionUpdatedEvent",
            PayloadJson = "{\"accountId\":\"acc-1\"}"
        };
        store.Enqueue(record);

        FakePublisherDependency? observedDep = null;
        SagaOutboxRecord? observedRecord = null;
        ISagaOutboxTransport? observedTransport = null;

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<FakePublisherDependency>();
        services.AddSingleton<ISagaOutboxStore>(store);
        services.AddSingleton<ISagaOutboxTransport>(transport);

        var builder = services.AddNpOnSaga();
        // Simulate two fluent calls (e.g. AddSagaRabbitMq + UseRabbitMqOutboxRelay)
        var syncOptionsFirst = builder.EnsureOutboxRelayWorkerRegistered(opt => opt.BatchSize = 50);
        var syncOptionsSecond = builder.EnsureOutboxRelayWorkerRegistered(opt =>
        {
            opt.Enabled = true;
            opt.PollIntervalMs = 200;
        });

        Assert.Same(syncOptionsFirst, syncOptionsSecond);

        services.AddOptions<SagaOutboxRelayOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
            {
                var dep = sp.GetRequiredService<FakePublisherDependency>();
                opts.RegisterCustomPublisher("PermissionUpdatedEvent", (rec, tr, ct) =>
                {
                    observedDep = dep;
                    observedRecord = rec;
                    observedTransport = tr;
                    return Task.CompletedTask;
                });
            });

        services.PostConfigure<SagaOutboxRelayOptions>(opts => opts.MaxRetryCount = 25);

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var resolvedOptions = sp.GetRequiredService<SagaOutboxRelayOptions>();
        var resolvedIOptions = sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>();

        Assert.Same(syncOptionsFirst, resolvedOptions);
        Assert.Same(resolvedOptions, resolvedIOptions.Value);
        Assert.Equal(50, resolvedOptions.BatchSize);
        Assert.Equal(200, resolvedOptions.PollIntervalMs);
        Assert.Equal(25, resolvedOptions.MaxRetryCount);
        Assert.True(resolvedOptions.Enabled);

        var worker = sp.GetRequiredService<SagaOutboxRelayWorker>();
        var hostedWorker = sp.GetServices<IHostedService>().OfType<SagaOutboxRelayWorker>().Single();
        Assert.Same(worker, hostedWorker);

        int published = await worker.ProcessBatchAsync();

        Assert.Equal(1, published);
        Assert.NotNull(observedDep);
        Assert.Equal("AccountEdgeAuthPublisher", observedDep!.Tag);
        Assert.Same(record, observedRecord);
        Assert.Same(transport, observedTransport);
        Assert.Equal([101L], store.PublishedIds);
        Assert.Empty(transport.PublishedFallbackRecords);
    }

    [Fact]
    public void EnsureOutboxRelayWorkerRegistered_WhenDirectInstanceRegisteredEarlier_ShouldReplaceWithFactoryAndRunConfigureOptions()
    {
        var preRegistered = new SagaOutboxRelayOptions { BatchSize = 77 };
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(preRegistered);

        var builder = services.AddNpOnSaga();
        var returned = builder.EnsureOutboxRelayWorkerRegistered(opt => opt.PollIntervalMs = 150);

        services.AddOptions<SagaOutboxRelayOptions>()
            .Configure(opt => opt.MaxRetryCount = 19);

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var resolvedOptions = sp.GetRequiredService<SagaOutboxRelayOptions>();
        var resolvedIOptions = sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>();

        Assert.Same(preRegistered, returned);
        Assert.Same(preRegistered, resolvedOptions);
        Assert.Same(preRegistered, resolvedIOptions.Value);
        Assert.Equal(77, resolvedOptions.BatchSize);
        Assert.Equal(150, resolvedOptions.PollIntervalMs);
        Assert.Equal(19, resolvedOptions.MaxRetryCount);
    }

    [Fact]
    public async Task ExecuteAsync_WhenBeginBatchSessionFails_ShouldApplyBoundedExponentialBackoffAndResetOnSuccess()
    {
        var store = new InMemoryOutboxStore();
        // Fail first 3 attempts, then succeed on attempts 4 and 5, stopping after 5 calls.
        var transport = new RecordingOutboxTransport(failSessionCount: 3, signalAfterCalls: 5);
        var options = new SagaOutboxRelayOptions
        {
            Enabled = true,
            PollIntervalMs = 60,
            BatchSize = 10
        };

        using var worker = new SagaOutboxRelayWorker(
            outboxStore: store,
            transport: transport,
            options: options,
            logger: NullLogger<SagaOutboxRelayWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);

        await transport.EnoughCallsReached.WaitAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);

        List<long> timestamps;
        lock (transport.SessionCallElapsedMs)
        {
            timestamps = [.. transport.SessionCallElapsedMs];
        }

        Assert.True(timestamps.Count >= 5, $"Expected at least 5 poll attempts, got {timestamps.Count}");

        long delayAfterFail1 = timestamps[1] - timestamps[0]; // expected ~120ms (60 * 2^1)
        long delayAfterFail2 = timestamps[2] - timestamps[1]; // expected ~240ms (60 * 2^2)
        long delayAfterFail3 = timestamps[3] - timestamps[2]; // expected ~480ms (60 * 2^3)
        long delayAfterRecovery4 = timestamps[4] - timestamps[3]; // expected ~60ms (reset to PollIntervalMs)

        Assert.True(delayAfterFail2 > delayAfterFail1 * 1.2 || delayAfterFail3 > delayAfterFail1 * 2,
            $"Expected exponential backoff growth; delays were [{delayAfterFail1}, {delayAfterFail2}, {delayAfterFail3}] ms");
        Assert.True(delayAfterFail3 >= 300,
            $"Expected 3rd failure backoff >= 300ms (nominal 480ms), actual {delayAfterFail3}ms");
        Assert.True(delayAfterRecovery4 < delayAfterFail3,
            $"Expected backoff reset after recovery (< {delayAfterFail3}ms), actual {delayAfterRecovery4}ms");
    }

    [Fact]
    public async Task SagaOutboxRelayWorker_ConstructorBackwardCompatibilityAndTransientRetry_ShouldWork()
    {
        using var defaultWorker = new SagaOutboxRelayWorker();
        Assert.Equal(0, await defaultWorker.ProcessBatchAsync());

        var store = new InMemoryOutboxStore();
        store.Enqueue(new SagaOutboxRecord
        {
            OutboxId = 55,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = "acc-55",
            KeyHash = 55,
            EventType = "PermissionUpdatedEvent",
            RetryCount = 0
        });

        var options = new SagaOutboxRelayOptions { MaxRetryCount = 3 };
        using var worker = new SagaOutboxRelayWorker(
            outboxStore: store,
            transport: null,
            options: options,
            logger: NullLogger<SagaOutboxRelayWorker>.Instance,
            publishOverride: static (_, _) => throw new InvalidOperationException("Transient failure"),
            dlqPublishOverride: static (_, _) => Task.FromResult(true),
            telemetryObserver: null);

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(0, processed);
        Assert.Single(store.TransientFailures);
        Assert.Equal(55, store.TransientFailures[0].OutboxId);
        Assert.Equal(1, store.TransientFailures[0].NextRetryCount);
    }

    [Fact]
    public void ERedisCommand_NewAtomicMembers_ShouldExistWithUniqueValuesAndEnglishDisplayNames()
    {
        ERedisCommand[] requiredNewMembers =
        [
            ERedisCommand.HashGet,
            ERedisCommand.HashDelete,
            ERedisCommand.SortedSetAdd,
            ERedisCommand.SortedSetRemove,
            ERedisCommand.SortedSetRangeByScore,
            ERedisCommand.SortedSetRemoveRangeByScore,
            ERedisCommand.StringIncrement
        ];

        var allValues = Enum.GetValues<ERedisCommand>();
        var distinctNumericValues = allValues.Select(static v => (int)v).Distinct().ToArray();
        Assert.Equal(allValues.Length, distinctNumericValues.Length);

        foreach (var member in requiredNewMembers)
        {
            Assert.Contains(member, allValues);
        }

        foreach (var command in allValues)
        {
            MemberInfo memberInfo = typeof(ERedisCommand).GetMember(command.ToString()).Single();
            var display = memberInfo.GetCustomAttribute<DisplayAttribute>();
            Assert.NotNull(display);
            Assert.False(string.IsNullOrWhiteSpace(display!.Name), $"Missing Display.Name on ERedisCommand.{command}");
            Assert.All(display.Name!, static ch => Assert.True(char.IsAscii(ch), $"Non-ASCII Display.Name on {ch}"));
        }
    }
}
