using System.ComponentModel;
using System.Runtime.InteropServices;
using Bohm.Runtime.Host.Credentials;

namespace Bohm.Runtime.Tests.Credentials;

public sealed class WindowsCredentialVaultTests
{
    [Fact]
    public void A_secret_round_trips_through_the_windows_credential_manager_and_can_be_removed()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Windows Credential Manager exists only on Windows.");
            return;
        }

        // A unique service keeps the test away from any real entry.
        var vault = new WindowsCredentialVault("BohmTest-" + Guid.NewGuid().ToString("n"));
        try
        {
            Assert.Null(vault.Read("llm/openai"));

            vault.Write("llm/openai", "sk-테스트-🔑");
            Assert.Equal("sk-테스트-🔑", vault.Read("llm/openai"));

            vault.Write("llm/openai", "replaced");
            Assert.Equal("replaced", vault.Read("llm/openai"));
        }
        finally
        {
            vault.Delete("llm/openai");
        }

        Assert.Null(vault.Read("llm/openai"));
        vault.Delete("llm/openai"); // Deleting what is absent is not an error.
    }

    [Fact]
    public void A_signed_in_session_larger_than_one_credential_entry_round_trips_and_leaves_nothing_behind()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Windows Credential Manager exists only on Windows.");
            return;
        }

        // An OIDC session as the account keeps it — an ID token and an access token (JWTs) and a refresh token —
        // passes the 2,560 bytes one Credential Manager entry holds; it was refused before the vault kept it in parts.
        static string Jwt(int claims) => string.Join('.', Convert.ToBase64String(new byte[64]), Convert.ToBase64String(new byte[claims]), Convert.ToBase64String(new byte[256]));
        var session = System.Text.Json.JsonSerializer.Serialize(new { id_token = Jwt(900), access_token = Jwt(700), refresh_token = Guid.NewGuid().ToString("n") + Guid.NewGuid().ToString("n"), expires_at = 1792412751 });
        Assert.True(session.Length * 2 > 2560);

        var vault = new WindowsCredentialVault("BohmTest-" + Guid.NewGuid().ToString("n"));
        try
        {
            vault.Write("cloud/session", session);
            Assert.Equal(session, vault.Read("cloud/session"));

            vault.Write("cloud/session", "short"); // a shorter secret takes the parts the long one left
            Assert.Equal("short", vault.Read("cloud/session"));
            vault.Write("cloud/session", session);
        }
        finally
        {
            vault.Delete("cloud/session");
        }

        Assert.Null(vault.Read("cloud/session"));
    }

    [Fact]
    public void An_entry_an_earlier_version_left_is_not_read_and_goes_when_the_key_is_changed_or_removed()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Windows Credential Manager exists only on Windows.");
            return;
        }

        var service = "BohmTest-" + Guid.NewGuid().ToString("n");
        var vault = new WindowsCredentialVault(service);
        WriteOldEntry($"{service}/llm/anthropic", "sk-ant-예전");
        WriteOldEntry($"{service}/llm/openai", "sk-stale");
        try
        {
            Assert.Null(vault.Read("llm/anthropic"));

            vault.Write("llm/anthropic", "sk-ant-새");
            Assert.Equal("sk-ant-새", vault.Read("llm/anthropic"));
            Assert.False(OldEntryExists($"{service}/llm/anthropic"));

            vault.Delete("llm/openai");
            Assert.False(OldEntryExists($"{service}/llm/openai"));
        }
        finally
        {
            vault.Delete("llm/anthropic");
            vault.Delete("llm/openai");
        }
    }

    private static bool OldEntryExists(string target)
    {
        if (!CredRead(target, 1, 0, out var handle)) return false;
        CredFree(handle);
        return true;
    }

    private static void WriteOldEntry(string target, string secret)
    {
        var blob = System.Text.Encoding.Unicode.GetBytes(secret);
        var blobPointer = Marshal.AllocHGlobal(blob.Length);
        var targetPointer = Marshal.StringToHGlobalUni(target);
        try
        {
            Marshal.Copy(blob, 0, blobPointer, blob.Length);
            var credential = new OldCredential { Type = 1, TargetName = targetPointer, CredentialBlobSize = (uint)blob.Length, CredentialBlob = blobPointer, Persist = 2 };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.FreeHGlobal(targetPointer);
            Marshal.FreeHGlobal(blobPointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OldCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref OldCredential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
}
