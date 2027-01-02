using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using BargCore;

namespace Barg;

/// The user's AI keys in Windows Credential Manager, one per provider. They stay on this PC (no roaming).
sealed unsafe partial class CredentialStore : IKeyStore
{
    const uint Generic = 1, LocalMachine = 2;
    const int NotFound = 1168;

    static string Target(string provider) => $"Barg AI Key ({provider})";

    public bool HasKey(string provider)
    {
        if (!CredRead(Target(provider), Generic, 0, out var credential)) return false;
        CredFree(credential);
        return true;
    }

    public string? Key(string provider)
    {
        if (!CredRead(Target(provider), Generic, 0, out var credential)) return null;
        try { return Encoding.UTF8.GetString(credential->Blob, (int)credential->BlobSize); }
        finally { CredFree(credential); }
    }

    public void Save(string key, string provider)
    {
        byte[] blob = Encoding.UTF8.GetBytes(key);
        fixed (byte* bytes = blob)
        fixed (char* target = Target(provider), user = provider)
        {
            var credential = new Credential { Type = Generic, Persist = LocalMachine, Target = target, User = user, Blob = bytes, BlobSize = (uint)blob.Length };
            if (!CredWrite(&credential, 0))
                throw new InvalidOperationException($"The key works, but it couldn’t be saved in Windows Credential Manager: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        }
    }

    public void Remove(string provider)
    {
        if (!CredDelete(Target(provider), Generic, 0) && Marshal.GetLastPInvokeError() is var error && error != NotFound)
            throw new InvalidOperationException($"The key couldn’t be removed from Windows Credential Manager: {new Win32Exception(error).Message}");
    }

    /// CREDENTIALW
    [StructLayout(LayoutKind.Sequential)]
    struct Credential
    {
        public uint Flags, Type;
        public char* Target, Comment;
        public long LastWritten;
        public uint BlobSize;
        public byte* Blob;
        public uint Persist, AttributeCount;
        public void* Attributes;
        public char* TargetAlias, User;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out Credential* credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(Credential* credential);
}
