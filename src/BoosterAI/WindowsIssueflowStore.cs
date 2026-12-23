using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>One generic Windows credential per user on this machine. Never goes through AppConfig or export.</summary>
internal sealed unsafe class WindowsIssueflowStore : IIssueflowTokenStore
{
    private const string Target = "BoosterAI/Issueflow";
    private const uint Generic = 1, LocalMachine = 2;
    private const int NotFound = 1168;

    public string? Read()
    {
        if (!CredReadW(Target, Generic, 0, out var credential))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new Win32Exception();
        }
        try
        {
            if (credential->BlobSize is 0 or > 2048 || credential->BlobSize % 2 != 0) return "";
            return new string(credential->Blob, 0, (int)credential->BlobSize / sizeof(char));
        }
        finally
        {
            if (credential->Blob != null) new Span<byte>(credential->Blob, (int)credential->BlobSize).Clear();
            CredFree(credential);
        }
    }

    public void Write(string token)
    {
        fixed (char* target = Target, blob = token, user = "Issueflow")
        {
            var credential = new Credential
            {
                Type = Generic, TargetName = target, Persist = LocalMachine, UserName = user,
                Blob = blob, BlobSize = (uint)token.Length * sizeof(char)
            };
            if (!CredWriteW(&credential, 0)) throw new Win32Exception();
        }
    }

    public void Delete()
    {
        if (!CredDeleteW(Target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new Win32Exception();
    }

    // wincred.h CREDENTIALW. Keep the blob length explicit, without a terminator.
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public char* TargetName;
        public char* Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public char* Blob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias;
        public char* UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out Credential* credential);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CredWriteW(Credential* credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(Credential* credential);
}
