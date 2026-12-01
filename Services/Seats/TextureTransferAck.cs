using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>One announcement, one successful open acknowledgement. An ACK is
/// not authority to remotely close a numeric handle after publication.</summary>
internal sealed class TextureTransferAck
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Guid Id { get; } = Guid.NewGuid();

    internal static Guid ReadId(JsonObject json)
    {
        if (!Guid.TryParseExact(json["transferId"]?.GetValue<string>(), "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Invalid presentation texture transfer identity.");
        return id;
    }

    internal static JsonObject Opened(Guid id) => new()
    {
        ["op"] = "textures_opened", ["transferId"] = id.ToString("N")
    };

    internal void Acknowledge(JsonObject json)
    {
        if (json["op"]?.GetValue<string>() != "textures_opened" || ReadId(json) != Id || !_opened.TrySetResult())
            throw new InvalidDataException("Unexpected presentation texture acknowledgement.");
    }

    internal void Wait(CancellationToken cancellationToken) =>
        _opened.Task.WaitAsync(TimeSpan.FromSeconds(25), cancellationToken).GetAwaiter().GetResult();
}
