using System.Text.Json;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Bounded protected records for privileged device changes. A legacy
/// file is evidence for manual review, never a source of rollback instructions.</summary>
internal static class DeviceRollbackJournal
{
    // Serialize management-plane PnP mutations across driver and ACL paths.
    // Never take this gate from an OS enumeration callback or an input reader.
    internal static readonly object MutationGate = new();

    internal const string UsbKey = "L$OpenStreamMS_UsbCaptureRollback";
    internal const string AccessKey = "L$OpenStreamMS_DeviceAccessRollback";

    internal static void RequireNoLegacy(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new InvalidOperationException("Review the legacy device rollback file before reserving devices.");
    }

    internal static List<T> Decode<T>(string? value, Func<T, string> id)
    {
        if (value is null) return [];
        if (!value.StartsWith("1\n", StringComparison.Ordinal) || value.Length > 4096)
            throw new InvalidDataException("Invalid device rollback record version or length.");
        var records = JsonSerializer.Deserialize<List<T>>(value[2..]) ?? throw new InvalidDataException("Missing rollback records.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (record is null || !ValidDeviceId(id(record)) || !ids.Add(id(record)))
                throw new InvalidDataException("Invalid or duplicate rollback device identity.");
        }
        return records;
    }

    internal static bool ValidDeviceId(string? value) => value is { Length: > 0 and <= 200 } &&
        value.Split('\\') is { Length: 3 } parts && parts.All(p => p.Length != 0 && p is not ("." or "..") &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '&' or '.' or '{' or '}' or '#'));

    internal static List<T> Read<T>(string key, Func<T, string> id) => Decode(LsaPrivateData.Read(key), id);

    internal static void Write<T>(string key, List<T> records, Func<T, string> id)
    {
        if (records.Count == 0) { LsaPrivateData.Delete(key); return; }
        var value = "1\n" + JsonSerializer.Serialize(records);
        _ = Decode(value, id);
        LsaPrivateData.Write(key, value); // Refuse before mutation if the protected store is full.
    }
}
