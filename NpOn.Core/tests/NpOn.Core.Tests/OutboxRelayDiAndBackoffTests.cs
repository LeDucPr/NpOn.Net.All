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
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Metadata;
using Common.Extensions.NpOn.Saga.Runtime;

namespace NpOn.Core.Tests;

public sealed class OutboxRelayDiAndBackoffTests
{
    private sealed class FakePublisherDependency
    {
        public string Tag { get; } = "AccountEdgeAuthPublisher";
    }

    private sealed class CustomRelayValidator(string forbiddenExchange) : IValidateOptions<SagaOutboxRelayOptions>
    {
        public int InvocationCount { get; private set; }

        public ValidateOptionsResult Validate(string? name, SagaOutboxRelayOptions options)
        {
            InvocationCount++;
            return string.Equals(options.ExchangeName, forbiddenExchange, StringComparison.Ordinal)
                ? ValidateOptionsResult.Fail($"Exchange '{forbiddenExchange}' is forbidden by custom validator.")
                : ValidateOptionsResult.Success;
        }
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
    public async Task EnsureOutboxRelayWorkerRegistered_WithAddOptionsConfigureIServiceProvider_ShouldSharePerContainerSingletonAndInvokeCustomPublisher()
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
        // Simulate two fluent calls (e.g. AddNpOnSagaRabbitMq + UseRabbitMqOutboxRelay)
        var placeholderFirst = builder.EnsureOutboxRelayWorkerRegistered(opt => opt.BatchSize = 50);
        var placeholderSecond = builder.EnsureOutboxRelayWorkerRegistered(opt =>
        {
            opt.Enabled = true;
            opt.PollIntervalMs = 200;
        });

        Assert.NotSame(placeholderFirst, placeholderSecond);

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

        Assert.NotSame(placeholderFirst, resolvedOptions);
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
    public void EnsureOutboxRelayWorkerRegistered_AcrossTwoBuildServiceProviderCalls_ShouldIsolateMutableOptionsState()
    {
        int configureInvocations = 0;

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        services.AddNpOnSaga()
            .EnsureOutboxRelayWorkerRegistered(opt =>
            {
                configureInvocations++;
                opt.BatchSize = 64;
                opt.PollIntervalMs = 150;
            });

        using var sp1 = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        using var sp2 = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var opts1 = sp1.GetRequiredService<SagaOutboxRelayOptions>();
        var opts2 = sp2.GetRequiredService<SagaOutboxRelayOptions>();

        Assert.NotSame(opts1, opts2);
        Assert.Same(opts1, sp1.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value);
        Assert.Same(opts2, sp2.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value);
        Assert.Equal(2, configureInvocations);

        // Mutating container 1's options must never leak into container 2.
        opts1.BatchSize = 999;
        opts1.RegisterCustomPublisher("OnlyInSp1", static (_, _, _) => Task.CompletedTask);

        Assert.Equal(64, opts2.BatchSize);
        Assert.False(opts2.TryGetCustomPublisher("OnlyInSp1", out _));
    }

    [Theory]
    [InlineData(0, 100, 5, 120, "npon.saga.events")]
    [InlineData(10, 0, 5, 120, "npon.saga.events")]
    [InlineData(10, 100, 0, 120, "npon.saga.events")]
    [InlineData(10, 100, 5, 0, "npon.saga.events")]
    [InlineData(10, 100, 5, 120, "   ")]
    public void EnsureOutboxRelayWorkerRegistered_ValidateOnStart_ShouldRejectInvalidOptions(
        int batchSize,
        int pollIntervalMs,
        int maxRetryCount,
        int staleSeconds,
        string exchangeName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        services.AddNpOnSaga()
            .EnsureOutboxRelayWorkerRegistered(opt =>
            {
                opt.Enabled = true;
                opt.BatchSize = batchSize;
                opt.PollIntervalMs = pollIntervalMs;
                opt.MaxRetryCount = maxRetryCount;
                opt.StaleProcessingRecoverySeconds = staleSeconds;
                opt.ExchangeName = exchangeName;
            });

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        IStartupValidator startupValidator = sp.GetRequiredService<IStartupValidator>();
        Assert.Throws<OptionsValidationException>(() => startupValidator.Validate());
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value);
    }

    [Fact]
    public void EnsureOutboxRelayWorkerRegistered_CustomIValidateOptions_ShouldExecuteViaOptionsFactoryAndValidateOnStart()
    {
        var customValidator = new CustomRelayValidator("forbidden.exchange");

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IValidateOptions<SagaOutboxRelayOptions>>(customValidator);

        services.AddNpOnSaga()
            .EnsureOutboxRelayWorkerRegistered(opt => opt.ExchangeName = "forbidden.exchange");

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        IStartupValidator startupValidator = sp.GetRequiredService<IStartupValidator>();
        OptionsValidationException ex = Assert.Throws<OptionsValidationException>(() => startupValidator.Validate());
        Assert.Contains("forbidden.exchange", ex.Message, StringComparison.Ordinal);
        Assert.True(customValidator.InvocationCount >= 1);
    }

    [Fact]
    public void EnsureOutboxRelayWorkerRegistered_WhenDirectInstanceRegisteredEarlier_ShouldNotRemoveExistingDescriptor()
    {
        var preRegistered = new SagaOutboxRelayOptions { BatchSize = 77 };
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(preRegistered);

        services.AddNpOnSaga()
            .EnsureOutboxRelayWorkerRegistered(opt => opt.PollIntervalMs = 150);

        services.AddOptions<SagaOutboxRelayOptions>()
            .Configure(opt => opt.MaxRetryCount = 19);

        // Must preserve caller's explicit descriptor without destructive RemoveAt mutation.
        Assert.Contains(services, d =>
            d.ServiceType == typeof(SagaOutboxRelayOptions) && ReferenceEquals(d.ImplementationInstance, preRegistered));

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        // Direct resolution respects the caller's explicit singleton; IOptions<T> runs full OptionsFactory pipeline.
        Assert.Same(preRegistered, sp.GetRequiredService<SagaOutboxRelayOptions>());
        SagaOutboxRelayOptions optionsValue = sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value;
        Assert.NotSame(preRegistered, optionsValue);
        Assert.Equal(150, optionsValue.PollIntervalMs);
        Assert.Equal(19, optionsValue.MaxRetryCount);
    }

    [Fact]
    public void EnsureAuditFlushWorkerRegistered_ShouldIsolateServiceProvidersAndValidateOnStart()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        services.AddNpOnSaga()
            .EnsureAuditFlushWorkerRegistered(opt => opt.FlushIntervalMs = 40);

        using var sp1 = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var sp2 = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        var opts1 = sp1.GetRequiredService<SagaAuditFlushOptions>();
        var opts2 = sp2.GetRequiredService<SagaAuditFlushOptions>();
        Assert.NotSame(opts1, opts2);
        Assert.Same(opts1, sp1.GetRequiredService<IOptions<SagaAuditFlushOptions>>().Value);

        opts1.FlushIntervalMs = 999;
        Assert.Equal(40, opts2.FlushIntervalMs);

        // Invalid audit options fail ValidateOnStart via IStartupValidator
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        invalidServices.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        invalidServices.AddNpOnSaga()
            .EnsureAuditFlushWorkerRegistered(opt =>
            {
                opt.FlushIntervalMs = 0;
                opt.AuditTableName = "bad; DROP TABLE x--";
            });

        using var invalidSp = invalidServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        Assert.Throws<OptionsValidationException>(() => invalidSp.GetRequiredService<IStartupValidator>().Validate());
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
            logger: NullLogger<SagaOutboxRelayWorker>.Instance)
        {
            // Keep nominal jitter deterministic for CI wall-clock stability while jitter bounds are tested separately.
            JitterSampleProvider = static () => 0.5d
        };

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
    public void ComputeBackoffDelayMs_ShouldApplyBoundedPlusMinus20PercentJitterAndCap()
    {
        // Zero failures returns base poll (clamped to >= 50ms) without jitter
        Assert.Equal(50, SagaOutboxRelayWorker.ComputeBackoffDelayMs(10, 0, 0.0d));
        Assert.Equal(100, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 0, 1.0d));

        // Failure 1 with poll=100 -> nominal 200ms, ±20% = [160, 240]
        Assert.Equal(160, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 1, 0.0d));
        Assert.Equal(200, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 1, 0.5d));
        Assert.Equal(240, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 1, 1.0d));

        // Failure 3 with poll=100 -> nominal 800ms, ±20% = [640, 960]
        Assert.Equal(640, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 3, 0.0d));
        Assert.Equal(800, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 3, 0.5d));
        Assert.Equal(960, SagaOutboxRelayWorker.ComputeBackoffDelayMs(100, 3, 1.0d));

        // At cap (10,000ms), -20% drops to 8,000ms while +20% stays strictly capped at 10,000ms
        Assert.Equal(8_000, SagaOutboxRelayWorker.ComputeBackoffDelayMs(250, 20, 0.0d));
        Assert.Equal(10_000, SagaOutboxRelayWorker.ComputeBackoffDelayMs(250, 20, 0.5d));
        Assert.Equal(10_000, SagaOutboxRelayWorker.ComputeBackoffDelayMs(250, 20, 1.0d));

        // Default Random.Shared overload stays strictly inside ±20% bounds and spreads values across replicas
        var samples = new HashSet<int>();
        for (int i = 0; i < 64; i++)
        {
            int delay = SagaOutboxRelayWorker.ComputeBackoffDelayMs(250, 3); // nominal 2000ms -> [1600, 2400]
            Assert.InRange(delay, 1_600, 2_400);
            samples.Add(delay);
        }

        Assert.True(samples.Count > 1, "Expected randomized jitter to spread delays across retries.");
    }

    [Fact]
    public void ISagaTelemetryObserver_ShouldResideInNpOnCoreWithTypeForwardingFromNpOnSaga()
    {
        Assert.Equal("NpOn.Core", typeof(ISagaTelemetryObserver).Assembly.GetName().Name);
        Assert.Equal("NpOn.Core", typeof(SagaTelemetryEvent).Assembly.GetName().Name);
        Assert.Equal("NpOn.Core", typeof(ESagaTelemetryStage).Assembly.GetName().Name);

        Type[] forwarded = typeof(SagaOutboxRelayWorker).Assembly.GetForwardedTypes();
        Assert.Contains(typeof(ISagaTelemetryObserver), forwarded);
        Assert.Contains(typeof(SagaTelemetryEvent), forwarded);
        Assert.Contains(typeof(ESagaTelemetryStage), forwarded);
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
