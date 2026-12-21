using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SkreetOs
{
    // One secret in Windows Credential Manager (Generic Credentials), for this Windows account on this PC only. SkreetOs
    // keeps the hub's token there (Sync/SyncPc.cs): it never goes into a file.
    internal sealed class CredentialVault(string name) : ITokenVault
    {
        const int Generic = 1, LocalMachine = 2, NotFound = 1168;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Credential
        {
            public int Flags, Type;
            public string TargetName, Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int BlobSize;
            public IntPtr Blob;
            public int Persist, AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias, UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref Credential credential, int flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDeleteW(string target, int type, int flags);
        [DllImport("advapi32.dll")] static extern void CredFree(IntPtr buffer);

        // One Windows account holds one profile, but the name says which, so it can be recognised in Credential Manager.
        public static CredentialVault For(Profile p) => new($"SkreetOs sync ({Profiles.Name(p)})");

        public string Read()
        {
            if (!CredReadW(name, Generic, 0, out var found))
            {
                int error = Marshal.GetLastWin32Error();
                return error == NotFound ? null : throw new Win32Exception(error);
            }
            try
            {
                var c = Marshal.PtrToStructure<Credential>(found);
                var bytes = new byte[c.BlobSize];
                if (bytes.Length > 0) Marshal.Copy(c.Blob, bytes, 0, bytes.Length);
                return Encoding.UTF8.GetString(bytes);
            }
            finally { CredFree(found); }
        }

        public void Save(string token)
        {
            var bytes = Encoding.UTF8.GetBytes(token);
            var blob = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                var c = new Credential { Type = Generic, TargetName = name, UserName = "SkreetOs", Comment = "This PC's key for its SkreetOs hub", BlobSize = bytes.Length, Blob = blob, Persist = LocalMachine };
                if (!CredWriteW(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(blob); }
        }

        public void Delete()
        {
            if (CredDeleteW(name, Generic, 0)) return;
            int error = Marshal.GetLastWin32Error();
            if (error != NotFound) throw new Win32Exception(error);
        }
    }
}
