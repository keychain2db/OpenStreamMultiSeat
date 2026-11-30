using System.Text.Json;
using OpenStreamMS.Core.Helpers;

try
{
    switch (args)
    {
        case ["verify", var root]:
            InstalledPayload.Verify(root);
            break;
        case ["snapshot", var root, var destination]:
            InstalledPayload.Snapshot(root, destination);
            break;
        case ["restore", var snapshot, var target]:
            InstalledPayload.Restore(snapshot, target);
            break;
        default:
            Console.Error.WriteLine("Usage: OpenStreamMS.Recovery verify <root> | snapshot <root> <destination> | restore <snapshot> <target>");
            return 2;
    }
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
    InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
