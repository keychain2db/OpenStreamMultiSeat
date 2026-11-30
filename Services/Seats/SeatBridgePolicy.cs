using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>Only the service may send presentation lifecycle commands. Agent
/// and presenter traffic is constrained independently before allocation/relay.</summary>
internal static class SeatBridgePolicy
{
    internal const int MaxCursorMessage = 4 * 1024 * 1024 + 24;
    internal const int MaxAudioMessage = 1024 * 1024;

    internal static bool AgentHeader(SeatMsg type, int length) => type switch
    {
        SeatMsg.Frame => length == 12,
        SeatMsg.CursorPos => length == 20,
        SeatMsg.CursorShape => length is > 24 and <= MaxCursorMessage,
        SeatMsg.Audio => length is > 0 and <= MaxAudioMessage,
        SeatMsg.Json => length is > 0 and <= SeatChannel.MaxHandshake,
        _ => false
    };

    internal static bool HostHeader(SeatMsg type, int length) => type switch
    {
        SeatMsg.Input => length == SeatInputEvent.Size,
        SeatMsg.Json => length is > 0 and <= SeatChannel.MaxHandshake,
        _ => false
    };

    internal static bool AgentPayload(SeatMsg type, byte[] data)
    {
        if (!AgentHeader(type, data.Length)) return false;
        if (type == SeatMsg.Frame) return BinaryPrimitives.ReadInt32LittleEndian(data) is >= 0 and < 3;
        if (type == SeatMsg.CursorShape)
        {
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
            uint pitch = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
            if (w is 0 or > 1024 || h == 0) return false;
            if (kind == 1) // monochrome AND/XOR masks
            {
                if (h > 2048 || (h & 1) != 0 || pitch < (w + 7) / 8) return false;
            }
            else if (kind is 2 or 4) // color / masked color
            {
                if (h > 1024 || pitch < w * 4) return false;
            }
            else return false;
            return (ulong)pitch * h <= (ulong)(data.Length - 24);
        }
        if (type != SeatMsg.Json) return true;
        var json = SeatChannel.ParseJson(data);
        return json["op"]?.GetValue<string>() switch
        {
            "audio_format" => json["sampleRate"]?.GetValue<int>() is >= 8000 and <= 384000 &&
                json["channels"]?.GetValue<int>() is >= 1 and <= 32 &&
                json["bits"]?.GetValue<int>() is 32 or -8 or -16 or -24 or -32,
            "audio_missing" => json["reason"]?.GetValue<string>() is { Length: <= 1024 },
            _ => false
        };
    }

    internal static bool HostMonitorMode(JsonObject json) => json["op"]?.GetValue<string>() == "monitor_mode" &&
        json["width"]?.GetValue<int>() is >= 1 and <= 16384 &&
        json["height"]?.GetValue<int>() is >= 1 and <= 16384;
}
