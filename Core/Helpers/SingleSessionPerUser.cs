using Microsoft.Win32;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Temporarily relax the same-user session setting only when a second
/// session is needed. Never infer ownership from a legacy registry journal.</summary>
internal static class SingleSessionPerUser
{
    private const string TsKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string Name = "fSingleSessionPerUser";
    private const string LegacyKey = @"SOFTWARE\OpenStreamMS\SingleSessionPerUser";
    internal const string Journal = "L$OpenStreamMS_SingleSessionRollback";
    private const int Missing = -1;
    private static readonly object Gate = new();
    private static int _holders;

    internal static int DecodeOriginal(string record) => record switch
    {
        "1:missing" => Missing,
        "1:enabled" => 1,
        _ => throw new InvalidOperationException("Invalid same-user session rollback record.")
    };

    public static IDisposable Suspend()
    {
        lock (Gate)
        {
            using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey);
            if (policy?.GetValue(Name) is { } forced)
            {
                if (forced is int value && value == 0) return Released.Instance;
                throw new InvalidOperationException("Group Policy does not permit a separate same-user RDP session.");
            }
            if (_holders == 0)
            {
                RestoreCore();
                int current = ReadCurrent();
                if (current == 0) return Released.Instance;
                // Preserve legacy evidence; its origin and previous value are unknown.
                using var legacy = Registry.LocalMachine.OpenSubKey(LegacyKey);
                if (legacy?.GetValue("Original") is not null)
                    throw new InvalidOperationException("Review the legacy same-user session rollback record before changing Windows policy.");
                LsaPrivateData.Write(Journal, current == Missing ? "1:missing" : "1:enabled");
                Write(0);
                Logger.Log($"[RDP] {Name} temporarily relaxed for a separate session.");
            }
            else if (ReadCurrent() != 0)
                throw new InvalidOperationException("The same-user session setting changed during another connection.");
            _holders++;
            return new Holder();
        }
    }

    public static void RestoreSaved()
    {
        lock (Gate)
        {
            if (_holders != 0) return;
            try { RestoreCore(); }
            catch (Exception ex) { Logger.Warning($"[RDP] Same-user session rollback requires review: {ex.Message}"); }
        }
    }

    private static void RestoreCore()
    {
        var record = LsaPrivateData.Read(Journal);
        if (record is null) return;
        int original = DecodeOriginal(record);
        // Compare before restoring. Do not overwrite an administrator's later setting.
        int current = ReadCurrent();
        if (current == 0) Write(original);
        else if (current != original)
            throw new InvalidOperationException("The same-user session setting no longer matches the recorded change.");
        LsaPrivateData.Delete(Journal);
    }

    private static void Release()
    {
        lock (Gate)
        {
            if (_holders == 0 || --_holders != 0) return;
            try { RestoreCore(); }
            catch (Exception ex) { Logger.Warning($"[RDP] Same-user session rollback requires review: {ex.Message}"); }
        }
    }

    private static int ReadCurrent()
    {
        using var key = Registry.LocalMachine.OpenSubKey(TsKey)
            ?? throw new InvalidOperationException("Missing Terminal Server configuration.");
        return key.GetValue(Name) switch
        {
            null => Missing,
            int value when value is 0 or 1 => value,
            _ => throw new InvalidOperationException("Unsupported same-user session setting.")
        };
    }

    private static void Write(int value)
    {
        using var key = Registry.LocalMachine.OpenSubKey(TsKey, writable: true)
            ?? throw new InvalidOperationException("Missing Terminal Server configuration.");
        if (value == Missing) key.DeleteValue(Name, throwOnMissingValue: false);
        else key.SetValue(Name, value, RegistryValueKind.DWord);
        key.Flush();
    }

    private sealed class Holder : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) Release(); }
    }

    private sealed class Released : IDisposable
    {
        public static readonly Released Instance = new();
        public void Dispose() { }
    }
}
