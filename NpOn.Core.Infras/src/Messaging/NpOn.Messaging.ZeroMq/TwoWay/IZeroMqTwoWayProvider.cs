using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.TwoWay;

public interface IZeroMqTwoWayProvider : IDisposable
{
    int HandlerCount { get; }
    bool BuildFactory(out string? errorString);
    Task<IMessagingResult?> SendAsync<TRequest>(TRequest request);
    Task<IMessagingResult?> SendAsync<TRequest>(string channel, TRequest request)
        => SendAsync(request);
}
