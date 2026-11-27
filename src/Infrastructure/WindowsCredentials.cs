using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Muqi.Infrastructure;

public sealed record Secret(string User, string Password);

public static class WindowsCredentials
{
    private const string Prefix = "Muqi/";
    public static void Write(string reference, Secret secret)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(secret.Password);
        if (bytes.Length > 2560) throw new ArgumentException("密码过长。");
        var blob = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential { Type = 1, Target = Prefix + reference, BlobSize = bytes.Length,
                Blob = blob, Persist = 2, User = secret.User };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法保存 Windows 凭据。");
        }
        finally
        {
            for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0);
            Array.Clear(bytes);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static Secret? Read(string reference)
    {
        if (reference.Length == 0) return null;
        if (!CredRead(Prefix + reference, 1, 0, out nint pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168) return null;
            throw new Win32Exception(error, "无法读取 Windows 凭据。");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return new(credential.User ?? "", Marshal.PtrToStringUni(credential.Blob, credential.BlobSize / 2) ?? "");
        }
        finally { CredFree(pointer); }
    }

    public static void Delete(string reference)
    {
        if (reference.Length > 0) CredDelete(Prefix + reference, 1, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public string? Target, Comment;
        public long LastWritten;
        public int BlobSize;
        public nint Blob;
        public int Persist, AttributeCount;
        public nint Attributes;
        public string? Alias, User;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string name, int type, int flags, out nint pointer);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string name, int type, int flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint pointer);
}

