using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Playdeck.Services
{
    public static class CredentialStore
    {
        private const string TargetName = "Playdeck/Roblox";
        private const int CredTypeGeneric = 1;
        private const int CredPersistLocalMachine = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref Credential credential, int flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string targetName, int type, int flags,
            out IntPtr credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string targetName, int type, int flags);

        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr credential);

        public static bool Write(string secret, string userName)
        {
            if (string.IsNullOrEmpty(secret)) return false;
            byte[] blob = Encoding.UTF8.GetBytes(secret);
            if (blob.Length > 2560) return false;
            IntPtr blobPtr = Marshal.AllocHGlobal(blob.Length);
            try
            {
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
                var credential = new Credential
                {
                    Type = CredTypeGeneric,
                    TargetName = TargetName,
                    CredentialBlobSize = blob.Length,
                    CredentialBlob = blobPtr,
                    Persist = CredPersistLocalMachine,
                    UserName = string.IsNullOrEmpty(userName) ? "Roblox" : userName,
                };
                return CredWrite(ref credential, 0);
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(blobPtr);
            }
        }

        public static string Read()
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                if (!CredRead(TargetName, CredTypeGeneric, 0, out ptr))
                    return "";
                var credential = Marshal.PtrToStructure<Credential>(ptr);
                if (credential.CredentialBlobSize <= 0
                    || credential.CredentialBlob == IntPtr.Zero)
                    return "";
                byte[] blob = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
                return Encoding.UTF8.GetString(blob);
            }
            catch
            {
                return "";
            }
            finally
            {
                if (ptr != IntPtr.Zero) CredFree(ptr);
            }
        }

        public static void Delete()
        {
            try { CredDelete(TargetName, CredTypeGeneric, 0); }
            catch { }
        }
    }
}
