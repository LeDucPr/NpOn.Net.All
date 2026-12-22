using ProtoBuf;

namespace Common.Extensions.NpOn.Messaging;

/// <summary>
/// Base Protobuf-serializable message payload contract shared across NpOn messaging brokers.
/// </summary>
[ProtoContract]
public abstract record CommonMessageContent
{
    protected CommonMessageContent()
    {
    }
}
