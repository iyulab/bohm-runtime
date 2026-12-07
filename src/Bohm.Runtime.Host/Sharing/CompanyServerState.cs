using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// What a company server keeps about who may use it, in <c>sharing/server.json</c> under the data root: connection codes
/// (each good for <see cref="CodeLifetime"/>) and the desktop runtimes that connected with one. Tokens are kept as their
/// SHA-256 only — the file alone lets no one in. The administration token is a separate file
/// (<c>sharing/admin-token</c>), readable by the server's own account only, so it can be said again at every start.
/// </summary>
internal sealed class CompanyServerState : IDisposable
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromHours(24);

    // Letters and digits that cannot be read as one another (no 0/O, 1/I/L, U).
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    private readonly string _folder;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Stored? _stored;

    public CompanyServerState(string dataRoot, TimeProvider time)
    {
        _folder = Path.Combine(dataRoot, "sharing");
        _time = time;
    }

    private string StatePath => Path.Combine(_folder, "server.json");

    private string AdminTokenPath => Path.Combine(_folder, "admin-token");

    public void Dispose() => _gate.Dispose();

    /// <summary>The administration token — made once, kept, and said again at every start.</summary>
    public string AdminToken()
    {
        Directory.CreateDirectory(_folder);
        if (File.Exists(AdminTokenPath))
        {
            var kept = File.ReadAllText(AdminTokenPath).Trim();
            if (kept.Length >= 32) return kept;
        }

        var token = NewToken();
        File.WriteAllText(AdminTokenPath, token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(AdminTokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return token;
    }

    /// <summary>The connection code in force, or a new one when there is none or it expired.</summary>
    public async Task<ConnectionCode> CurrentCodeAsync(bool renew, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var stored = await LoadAsync(cancel).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            stored.Codes.RemoveAll(c => c.ExpiresAt <= now);
            if (renew) stored.Codes.Clear();
            if (stored.Codes.Count == 0)
            {
                stored.Codes.Add(new StoredCode(NewCode(), now + CodeLifetime));
                await SaveAsync(stored, cancel).ConfigureAwait(false);
            }

            var code = stored.Codes[^1];
            return new ConnectionCode(code.Code, code.ExpiresAt);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Connects a desktop runtime that names a code in force: a new device, with a token only it holds. <see langword="null"/>
    /// when the code is not one in force (unknown or expired — which, is not said).
    /// </summary>
    public async Task<(Device Device, string Token)?> PairAsync(string code, string personName, CancellationToken cancel)
    {
        var normalized = NormalizeCode(code);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var stored = await LoadAsync(cancel).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            if (normalized is null || !stored.Codes.Any(c => c.ExpiresAt > now && CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(c.Code), Encoding.ASCII.GetBytes(normalized))))
                return null;

            var token = NewToken();
            var device = new Device(Guid.NewGuid().ToString("n"), personName, now);
            stored.Devices.Add(new StoredDevice(device.Id, device.PersonName, device.ConnectedAt, Hash(token)));
            await SaveAsync(stored, cancel).ConfigureAwait(false);
            return (device, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The device a bearer token belongs to, or <see langword="null"/>.</summary>
    public async Task<Device?> DeviceOfAsync(string token, CancellationToken cancel)
    {
        var hash = Hash(token);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var stored = await LoadAsync(cancel).ConfigureAwait(false);
            return stored.Devices.FirstOrDefault(d => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(d.TokenHash), Encoding.ASCII.GetBytes(hash))) is { } found
                ? new Device(found.Id, found.PersonName, found.ConnectedAt)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets a device: its token no longer lets it in.</summary>
    public async Task ForgetAsync(string deviceId, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var stored = await LoadAsync(cancel).ConfigureAwait(false);
            if (stored.Devices.RemoveAll(d => d.Id == deviceId) > 0) await SaveAsync(stored, cancel).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The connected devices, newest last.</summary>
    public async Task<IReadOnlyList<Device>> DevicesAsync(CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(cancel).ConfigureAwait(false)).Devices.Select(d => new Device(d.Id, d.PersonName, d.ConnectedAt)).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A code as people type it — any case, with or without the prefix and dashes — in the one form it is kept.</summary>
    internal static string? NormalizeCode(string? code)
    {
        if (code is null) return null;
        var letters = new string(code.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (letters.StartsWith("BOHM", StringComparison.Ordinal) && letters.Length == 16) letters = letters[4..];
        if (letters.Length != 12 || letters.Any(c => !CodeAlphabet.Contains(c, StringComparison.Ordinal))) return null;
        return $"BOHM-{letters[..4]}-{letters[4..8]}-{letters[8..]}";
    }

    private static string NewCode()
    {
        Span<char> letters = stackalloc char[12];
        for (var i = 0; i < letters.Length; i++) letters[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        var text = new string(letters);
        return $"BOHM-{text[..4]}-{text[4..8]}-{text[8..]}";
    }

    internal static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private async Task<Stored> LoadAsync(CancellationToken cancel)
    {
        if (_stored is not null) return _stored;
        if (File.Exists(StatePath))
        {
            await using var file = File.OpenRead(StatePath);
            _stored = await JsonSerializer.DeserializeAsync(file, SharingJson.Default.ServerStored, cancel).ConfigureAwait(false);
        }

        return _stored ??= new Stored([], []);
    }

    private async Task SaveAsync(Stored stored, CancellationToken cancel)
    {
        Directory.CreateDirectory(_folder);
        var temporary = StatePath + ".tmp";
        await using (var file = File.Create(temporary))
            await JsonSerializer.SerializeAsync(file, stored, SharingJson.Default.ServerStored, cancel).ConfigureAwait(false);
        File.Move(temporary, StatePath, overwrite: true);
        _stored = stored;
    }

    internal sealed record Stored(List<StoredCode> Codes, List<StoredDevice> Devices);

    internal sealed record StoredCode(string Code, DateTimeOffset ExpiresAt);

    internal sealed record StoredDevice(string Id, string PersonName, DateTimeOffset ConnectedAt, string TokenHash);
}

/// <summary>A connection code and when it stops working.</summary>
internal sealed record ConnectionCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>A desktop runtime connected to this server, and the name its person gave.</summary>
internal sealed record Device(string Id, string PersonName, DateTimeOffset ConnectedAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CompanyServerState.Stored), TypeInfoPropertyName = "ServerStored")]
[JsonSerializable(typeof(CompanyServer.AdminView))]
[JsonSerializable(typeof(CompanyServer.PairRequest))]
[JsonSerializable(typeof(CompanyServer.PairAnswer))]
[JsonSerializable(typeof(CompanyServer.HelloAnswer))]
[JsonSerializable(typeof(CompanyServer.SessionRequest))]
[JsonSerializable(typeof(CompanyServerClient.Stored), TypeInfoPropertyName = "ClientStored")]
[JsonSerializable(typeof(CompanyServerClient.View))]
[JsonSerializable(typeof(CompanyServerClient.ConnectRequest))]
[JsonSerializable(typeof(CompanyServerClient.Refusal))]
[JsonSerializable(typeof(CompanyServerClient.Left))]
[JsonSerializable(typeof(SharedApp))]
[JsonSerializable(typeof(AppShare))]
[JsonSerializable(typeof(UnreadStorage))]
[JsonSerializable(typeof(List<string>), TypeInfoPropertyName = "ListString")]
internal sealed partial class SharingJson : JsonSerializerContext;
