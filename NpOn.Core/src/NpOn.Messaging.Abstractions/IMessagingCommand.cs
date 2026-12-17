namespace Common.Extensions.NpOn.Messaging;

/// <summary>
/// Pure CLR command abstraction for messaging drivers.
/// </summary>
public interface IMessagingCommand
{
    string CommandText { get; }
    string? Topic { get; }
    ReadOnlyMemory<byte> Payload { get; }
    bool IsValidCommandText => !string.IsNullOrWhiteSpace(CommandText) || !string.IsNullOrWhiteSpace(Topic);
}
