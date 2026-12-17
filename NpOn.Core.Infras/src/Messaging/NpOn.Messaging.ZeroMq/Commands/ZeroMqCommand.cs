using System.Text;
using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Commands;

public class ZeroMqCommand : IMessagingCommand
{
    public string CommandText { get; }
    public Func<string, Task<string>>? Callback { get; }
    public string? Payload { get; }
    public string? MessageId { get; set; }
    public bool IsReply { get; set; }

    string? IMessagingCommand.Topic => CommandText;

    ReadOnlyMemory<byte> IMessagingCommand.Payload =>
        string.IsNullOrEmpty(Payload) ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(Payload);

    public bool IsValidCommandText => !string.IsNullOrWhiteSpace(CommandText);

    public ZeroMqCommand(string commandText, string? payload = null)
    {
        CommandText = commandText ?? string.Empty;
        Payload = payload;
    }

    public ZeroMqCommand(string commandText, Func<string, Task<string>> callback)
    {
        CommandText = commandText ?? string.Empty;
        Callback = callback;
    }
}
