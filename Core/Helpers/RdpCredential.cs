using OpenStreamMS.Services;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Temporary generic TERMSRV credential for the current Windows logon session.</summary>
internal sealed class RdpCredential : IDisposable
{
    private const uint Generic = 1;
    private const uint PersistSession = 1;
    private const int ErrorNotFound = 1168;
    private const int MaxBlobSize = 2560;
    private readonly string _target;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    private RdpCredential(string target) => _target = target;

    internal static RdpCredential Create(string target, string principal, string password)
    {
        if (password.Length > MaxBlobSize / sizeof(char) || password.Contains('\0'))
            throw new ArgumentException("RDP password is not supported by the Windows credential store.");

        // Do not replace a credential already owned by another application or a previous run.
        // ConnectLock serializes all OpenStreamMS writes for this reserved loopback target.
        if (CredRead(target, Generic, 0, out var existing))
        {
            CredFree(existing);
            throw new InvalidOperationException("A credential already exists for the RDP loopback target.");
        }
        int error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound)
            throw new Win32Exception(error, "Could not inspect the RDP credential target.");

        IntPtr blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                UserName = principal,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)(password.Length * sizeof(char)),
                Persist = PersistSession,
            };
            if (!CredWrite(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not store the temporary RDP credential.");
            return new RdpCredential(target);
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!CredDelete(_target, Generic, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
                Logger.Error($"[RDP] Could not remove the temporary loopback credential (Win32 {error}).");
        }
    }
}
