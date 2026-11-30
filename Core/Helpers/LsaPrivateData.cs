using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Protected local LSA private data for product-owned records.</summary>
internal static class LsaPrivateData
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_OBJECT_ATTRIBUTES
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public int Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr system, ref LSA_OBJECT_ATTRIBUTES attrs, int access, out IntPtr handle);
    [DllImport("advapi32.dll")] private static extern uint LsaStorePrivateData(IntPtr policy, ref LSA_UNICODE_STRING key, IntPtr data);
    [DllImport("advapi32.dll")] private static extern uint LsaRetrievePrivateData(IntPtr policy, ref LSA_UNICODE_STRING key, out IntPtr data);
    [DllImport("advapi32.dll")] private static extern uint LsaFreeMemory(IntPtr buffer);
    [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr handle);
    [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(uint status);

    private const int  POLICY_CREATE_SECRET           = 0x00000020;
    private const int  POLICY_GET_PRIVATE_INFORMATION = 0x00000004;
    private const uint STATUS_OBJECT_NAME_NOT_FOUND   = 0xC0000034;

    // Only missing data is treated as absent; malformed data must stop callers.
    internal static string? Read(string name)
    {
        return WithPolicy(policy => WithKey(name, (ref LSA_UNICODE_STRING key) =>
        {
            uint st = LsaRetrievePrivateData(policy, ref key, out var data);
            if (st == STATUS_OBJECT_NAME_NOT_FOUND) return null;
            Check(st, "LsaRetrievePrivateData");
            try
            {
                if (data == IntPtr.Zero) throw new InvalidOperationException("Missing private-data buffer.");
                var s = Marshal.PtrToStructure<LSA_UNICODE_STRING>(data);
                if (s.Length == 0 || s.Length % 2 != 0 || s.Length > 8192 || s.Buffer == IntPtr.Zero || s.MaximumLength < s.Length)
                    throw new InvalidOperationException("Invalid private-data buffer.");
                return Marshal.PtrToStringUni(s.Buffer, s.Length / 2) ?? throw new InvalidOperationException("Missing private-data value.");
            }
            finally
            {
                if (data != IntPtr.Zero) LsaFreeMemory(data);
            }
        }));
    }

    // Store a bounded local value; never log its contents.
    internal static void Write(string name, string valueText)
    {
        if (string.IsNullOrEmpty(valueText) || valueText.Length > 4096 || valueText.Contains('\0'))
            throw new ArgumentException("Invalid local private-data value.", nameof(valueText));
        WithPolicy(policy => WithKey(name, (ref LSA_UNICODE_STRING key) =>
        {
            var buffer = Marshal.StringToHGlobalUni(valueText);
            var value = new LSA_UNICODE_STRING
            {
                Length = (ushort)(valueText.Length * 2),
                MaximumLength = (ushort)(valueText.Length * 2),
                Buffer = buffer,
            };
            var valuePtr = Marshal.AllocHGlobal(Marshal.SizeOf<LSA_UNICODE_STRING>());
            try
            {
                Marshal.StructureToPtr(value, valuePtr, false);
                Check(LsaStorePrivateData(policy, ref key, valuePtr), "LsaStorePrivateData");
                return (string?)null;
            }
            finally
            {
                Marshal.FreeHGlobal(valuePtr);
                Marshal.ZeroFreeGlobalAllocUnicode(buffer);
            }
        }));
    }

    // Delete only the specified product-local key.
    internal static void Delete(string name)
    {
        WithPolicy(policy => WithKey(name, (ref LSA_UNICODE_STRING key) =>
        {
            uint st = LsaStorePrivateData(policy, ref key, IntPtr.Zero);
            if (st != STATUS_OBJECT_NAME_NOT_FOUND) Check(st, "LsaStorePrivateData");
            return (string?)null;
        }));
    }

    private delegate string? KeyAction(ref LSA_UNICODE_STRING key);

    private static string? WithKey(string name, KeyAction action)
    {
        if (!name.StartsWith("L$OpenStreamMS_", StringComparison.Ordinal) || name.Length > 256 || name.Any(char.IsControl))
            throw new ArgumentException("Invalid local private-data key.", nameof(name));
        var buffer = Marshal.StringToHGlobalUni(name);
        try
        {
            var key = new LSA_UNICODE_STRING
            {
                Length = (ushort)(name.Length * 2),
                MaximumLength = (ushort)((name.Length + 1) * 2),
                Buffer = buffer,
            };
            return action(ref key);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? WithPolicy(Func<IntPtr, string?> action)
    {
        var attrs = new LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>() };
        Check(LsaOpenPolicy(IntPtr.Zero, ref attrs, POLICY_CREATE_SECRET | POLICY_GET_PRIVATE_INFORMATION, out var policy), "LsaOpenPolicy");
        try { return action(policy); }
        finally { LsaClose(policy); }
    }

    private static void Check(uint status, string what)
    {
        if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status), what);
    }
}
