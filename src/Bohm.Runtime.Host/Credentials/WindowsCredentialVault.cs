using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Bohm.Runtime.Credentials;
using TauriKit.Credentials;

namespace Bohm.Runtime.Host.Credentials;

/// <summary>
/// The Windows Credential Manager, scoped to the signed-in user, through TauriKit.Credentials: one generic credential
/// per secret, named <c>&lt;name&gt;.&lt;service&gt;</c> and visible to the person in the Credential Manager control
/// panel — the entries a Tauri shell built on tauri-kit-credentials reads and writes too. A verification run passes
/// its own <paramref name="service"/> so it never touches the person's keys.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsCredentialVault(string service = "Bohm") : ICredentialVault
{
    private readonly TauriKit.Credentials.Credentials _entries = new(service, BuildKind.Release);

    /// <inheritdoc />
    public string? Read(string name) => _entries.Get(name);

    /// <inheritdoc />
    public void Write(string name, string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        _entries.Set(name, secret);
        DeleteOldEntry(name);
    }

    /// <inheritdoc />
    public void Delete(string name)
    {
        _entries.Delete(name);
        DeleteOldEntry(name);
    }

    // TODO(remove after 2027-06-30): versions up to 0.13.9 kept a secret as «<service>/<name>», and later ones copied it and
    // left the old entry. It is no longer read, but changing or removing a key removes it, so no copy of the key stays behind.
    private void DeleteOldEntry(string name)
    {
        const int GenericCredential = 1, NotFound = 1168;
        if (CredDelete($"{service}/{name}", GenericCredential, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != NotFound) throw new Win32Exception(error);
    }

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);
}
