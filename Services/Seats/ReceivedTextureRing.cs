using Microsoft.Win32.SafeHandles;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>Own the three NT handles transferred by the service until D3D
/// opens its own references. Never interpret agent-originated handle numbers.</summary>
internal sealed class ReceivedTextureRing : IDisposable
{
    internal const int Count = 3;
    private readonly SafeFileHandle[] _handles;
    private ReceivedTextureRing(long[] values) => _handles = values.Select(value => new SafeFileHandle(new IntPtr(value), true)).ToArray();

    internal static ReceivedTextureRing Parse(JsonNode? node)
    {
        if (node is not JsonArray { Count: 3 } array)
            throw new InvalidDataException("Unexpected presentation texture ring size.");
        var values = array.Select(value => value!.GetValue<long>()).ToArray();
        if (values.Any(value => value <= 0) || values.Distinct().Count() != Count)
            throw new InvalidDataException("Invalid presentation texture ring handles.");
        return new ReceivedTextureRing(values);
    }

    internal IntPtr this[int index] => _handles[index].DangerousGetHandle();
    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
    }
}
