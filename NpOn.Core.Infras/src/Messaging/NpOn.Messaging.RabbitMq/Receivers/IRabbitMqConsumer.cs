using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.RabbitMqExtMs.Receivers;

public interface IRabbitMqConsumer : IAsyncConsumerLifecycle
{
}

public interface IRabbitMqConsumer<T> : IRabbitMqConsumer where T : CommonMessageContent
{
    public abstract void AddHandler();
}