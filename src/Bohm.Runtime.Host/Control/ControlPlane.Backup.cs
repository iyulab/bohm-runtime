using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Bohm.Runtime.Adoption;
using Bohm.Runtime.Host.Adoption;
using Bohm.Runtime.TableImports;

namespace Bohm.Runtime.Host.Control;

/// <summary>
/// Copies of the whole data root, kept in a folder the person chose outside it (another disk, a shared folder) — so the
/// applications survive this computer, and come back on a new one:
/// <list type="table">
/// <item><term><c>POST /__control/backup</c></term><description><c>{ to, with? }</c> — makes a copy in a new folder under <c>to</c>, named by
/// the local time: every application as its export (open data folded in first — see <see cref="AdoptionCatalog.ExportAsync(string, string, Bohm.Runtime.Storage.KeyValueStore?, CancellationToken)"/>),
/// the person's AI choices, skills and tool servers, and the files under the data root that <c>with</c> names (relative paths — the caller's
/// own). A list of every file with its SHA-256 (<c>backup.json</c>) is written, then every file is read back and compared before the folder
/// takes its name. The newest <see cref="BackupsKept"/> copies this data root made are kept; copies others keep in the same folder are never touched. Answers <c>{ folder, createdAt, apps, records, bytes, shared, notCarried }</c> —
/// <c>notCarried</c> names the applications whose page keeps things in the browser's IndexedDB and has not mirrored it into its folder yet.
/// 400 <c>{ reason }</c>: <c>no-place</c> (<c>to</c> is not an existing folder) or <c>inside</c> (it is inside the data root); 409 <c>{ reason: "busy" }</c>
/// while another copy is made.</description></item>
/// <item><term><c>GET /__control/backup?at=</c></term><description>The newest copy this data root made in that folder — <c>{ latest }</c>, null when there is none (another's copies there do not count).</description></item>
/// <item><term><c>POST /__control/backup/check</c></term><description><c>{ from }</c> — a copy, or a folder holding copies (the newest is taken): read
/// back and compared with its list before anything is taken from it. Answers as making one does; 400 <c>{ reason }</c>: <c>no-backup</c>,
/// <c>damaged</c> (a file is missing or differs), <c>newer</c> (made by a newer format) or <c>not-empty</c> (applications are already here —
/// a copy comes back only into an empty data root). Copying it in is the caller's, while nothing runs on the data root: every file but
/// <c>backup.json</c>, to the same place under the data root.</description></item>
/// </list>
/// Left out of every copy: what only this computer can use or must not carry — locks, temporary folders, logs, downloaded updates, the
/// path of a local model file, the connection to an organization's server (its token; the new computer connects with a new code) and the
/// values of tool servers' <c>env</c> and <c>headers</c> (they hold keys). AI keys and sign-ins are never in the data root: they are kept by
/// the operating system's credential store.
/// </summary>
internal static partial class ControlPlane
{
    /// <summary>How many copies of one data root stay in the chosen folder.</summary>
    internal const int BackupsKept = 7;

    internal const string BackupFormat = "bohm.backup/1";
    internal const string BackupManifest = "backup.json";

    /// <summary>Who made a copy: a random id kept in the data root, not carried in the copy itself (a data root restored elsewhere makes its own).</summary>
    internal const string BackupOwnerFile = "backup-owner";
    private const string BackupNamePattern = "yyyy-MM-dd HHmmss";

    /// <summary>The runtime's own files at the top of the data root that a copy carries — the person's choices, not this computer's.</summary>
    private static readonly string[] BackedUpFiles =
        ["providers.json", "answer-model.json", "company-model.json", "edit-model.json", "agent-model.json", "company-model-learned.json", "skills-off.json", "mcp-off.json"];

    private static readonly string[] BackedUpFolders = ["skills", "removed"];
    // One copy at a time of each data root (a runtime is one data root; tests run several in one process).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BackupGates = new(StringComparer.Ordinal);

    private static async Task BackupAsync(HttpContext context, AdoptionCatalog catalog, CancellationToken cancel)
    {
        var response = context.Response;
        var asked = await ReadJsonAsync(context.Request, BackupJson.Default.BackupRequest, cancel).ConfigureAwait(false);
        var root = Path.GetFullPath(context.RequestServices.GetRequiredService<RuntimeHostOptions>().DataRoot);
        if (asked?.To is not { } place || !Path.IsPathFullyQualified(place) || !Directory.Exists(place))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await ControlProblems.RefuseAsync(response, "no-place").ConfigureAwait(false);
            return;
        }

        place = Path.GetFullPath(place);
        if (IsInside(place, root))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await ControlProblems.RefuseAsync(response, "inside").ConfigureAwait(false);
            return;
        }

        var gate = BackupGates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancel).ConfigureAwait(false))
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            await ControlProblems.RefuseAsync(response, "busy").ConfigureAwait(false);
            return;
        }

        try
        {
            var time = context.RequestServices.GetRequiredService<TimeProvider>();
            var createdAt = time.GetUtcNow();
            var name = TimeZoneInfo.ConvertTime(createdAt, time.LocalTimeZone).ToString(BackupNamePattern, CultureInfo.InvariantCulture);
            var target = Path.Combine(place, name);
            for (var n = 2; Directory.Exists(target); n++) target = Path.Combine(place, $"{name} ({n})");
            var partial = target + ".partial-" + Guid.NewGuid().ToString("n")[..8];
            try
            {
                var (apps, records, shared, notCarried) = await CopyAppsAsync(context, catalog, Path.Combine(partial, "adopted"), cancel).ConfigureAwait(false);
                foreach (var file in BackedUpFiles)
                    if (File.Exists(Path.Combine(root, file))) CopyFile(Path.Combine(root, file), Path.Combine(partial, file));
                foreach (var folder in BackedUpFolders)
                    if (Directory.Exists(Path.Combine(root, folder))) CopyTree(Path.Combine(root, folder), Path.Combine(partial, folder));
                CopyToolServersWithoutSecrets(Path.Combine(root, "mcp.json"), Path.Combine(partial, "mcp.json"));
                foreach (var extra in asked.With ?? [])
                {
                    if (string.IsNullOrWhiteSpace(extra) || Path.IsPathRooted(extra)) continue;
                    var from = Path.GetFullPath(Path.Combine(root, extra));
                    if (!IsInside(from, root) || from == root) continue;
                    var to = Path.Combine(partial, Path.GetRelativePath(root, from));
                    if (File.Exists(from)) CopyFile(from, to);
                    else if (Directory.Exists(from)) CopyTree(from, to);
                }

                var files = await HashTreeAsync(partial, cancel).ConfigureAwait(false);
                var manifest = new BackupManifestFile(BackupFormat, RuntimeVersion, createdAt, apps, records, files.Sum(f => f.Size), files, shared, notCarried, BackupOwner(root, create: true));
                await File.WriteAllBytesAsync(Path.Combine(partial, BackupManifest), JsonSerializer.SerializeToUtf8Bytes(manifest, BackupJson.Default.BackupManifestFile), cancel).ConfigureAwait(false);
                if (await CheckCopyAsync(partial, cancel).ConfigureAwait(false) is not { } verified) throw new IOException("The copy did not read back as written.");
                Bohm.Runtime.FolderMove.Move(partial, target);
                await PruneBackupsAsync(place, root, cancel).ConfigureAwait(false);
                await response.WriteAsJsonAsync(Summary(target, verified), BackupJson.Default.BackupSummary, cancellationToken: cancel).ConfigureAwait(false);
            }
            catch
            {
                if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task LatestBackupAsync(HttpContext context, CancellationToken cancel)
    {
        var place = context.Request.Query["at"].ToString();
        BackupSummary? latest = null;
        var root = Path.GetFullPath(context.RequestServices.GetRequiredService<RuntimeHostOptions>().DataRoot);
        if (Path.IsPathFullyQualified(place) && Directory.Exists(place))
            await foreach (var (copy, manifest) in OwnCopiesAsync(place, root, cancel).ConfigureAwait(false))
            {
                latest = Summary(copy, manifest);
                break;
            }

        await context.Response.WriteAsJsonAsync(new LatestBackup(latest), BackupJson.Default.LatestBackup, cancellationToken: cancel).ConfigureAwait(false);
    }

    private static async Task CheckBackupAsync(HttpContext context, AdoptionCatalog catalog, CancellationToken cancel)
    {
        var response = context.Response;
        var asked = await ReadJsonAsync(context.Request, BackupJson.Default.BackupCheckRequest, cancel).ConfigureAwait(false);
        string? copy = null;
        if (asked?.From is { } from && Path.IsPathFullyQualified(from) && Directory.Exists(from))
            copy = File.Exists(Path.Combine(from, BackupManifest)) ? Path.GetFullPath(from) : Copies(from).FirstOrDefault(c => File.Exists(Path.Combine(c, BackupManifest)));

        async Task RefuseAsync(string reason)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await ControlProblems.RefuseAsync(response, reason).ConfigureAwait(false);
        }

        if (copy is null)
        {
            await RefuseAsync("no-backup").ConfigureAwait(false);
            return;
        }

        if (await ReadManifestAsync(copy, cancel).ConfigureAwait(false) is not { } manifest)
        {
            await RefuseAsync("damaged").ConfigureAwait(false);
            return;
        }

        if (manifest.Format != BackupFormat)
        {
            await RefuseAsync("newer").ConfigureAwait(false);
            return;
        }

        if (await CheckCopyAsync(copy, cancel).ConfigureAwait(false) is null)
        {
            await RefuseAsync("damaged").ConfigureAwait(false);
            return;
        }

        if ((await catalog.ListAsync(cancel).ConfigureAwait(false)).Any(a => !a.Unsaved))
        {
            await RefuseAsync("not-empty").ConfigureAwait(false);
            return;
        }

        await response.WriteAsJsonAsync(Summary(copy, manifest), BackupJson.Default.BackupSummary, cancellationToken: cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Every application as its export; how many records the open ones hold here (lists of records under their keys, and records kept
    /// one by one, and what a page keeps in its browser storage as mirrored into its folder); how many are shared on a company server,
    /// whose records are there rather than in the copy; and the names of the applications whose page keeps things in the browser's
    /// IndexedDB with no mirror of it yet (not opened since) — what they keep there is not in the copy, and the person is told which.
    /// </summary>
    private static async Task<(int Apps, int Records, int Shared, List<string> NotCarried)> CopyAppsAsync(HttpContext context, AdoptionCatalog catalog, string into, CancellationToken cancel)
    {
        Directory.CreateDirectory(into);
        var openApps = context.RequestServices.GetRequiredService<OpenApps>();
        int apps = 0, records = 0, shared = 0;
        var notCarried = new List<string>();
        foreach (var app in await catalog.ListAsync(cancel).ConfigureAwait(false))
        {
            if (app.Unsaved) continue;   // not kept yet: it goes on its own after a while, and does not travel
            var open = app.ArchivedAt is null ? await openApps.GetAsync(app.Id).ConfigureAwait(false) : null;
            await WhileNotFetchingAsync(open, () => catalog.ExportAsync(app.Id, Path.Combine(into, app.Id), open?.Storage, cancel), cancel).ConfigureAwait(false);
            apps++;
            var browserStores = BrowserStoreRecords(Path.Combine(into, app.Id, BrowserStores.SnapshotFileName));
            if (browserStores is null && await KeepsInIndexedDbAsync(catalog, app.Id, cancel).ConfigureAwait(false) is { } html)
                notCarried.Add(app.Title ?? Sharing.AppSharing.TitleOf(html) ?? app.Id);
            if (open is null) continue;
            if (await open.Records.ShareAsync(cancel).ConfigureAwait(false) is not null)
            {
                shared++;
                continue;
            }

            // Each record once: the records kept one by one, and what is kept beside them — not again the lists they were carried
            // from. Gone back to a version that keeps lists, both count as they would once it is changed again.
            var items = open.Storage.GetItems();
            IReadOnlyList<string> aside = [];
            if (open.Records.HasLedger)
            {
                if (AdoptedAppServing.UsesRecords(await catalog.ReadHtmlAsync(app.Id, cancel).ConfigureAwait(false)))
                {
                    (items, aside) = await Sharing.RecordMigration.ForPageAsync(open.Records, items, cancel).ConfigureAwait(false);
                    records += (await open.Records.LedgerAsync(cancel).ConfigureAwait(false)).List().Count;
                }
                else
                {
                    records += (await Sharing.RecordMigration.TakenInAsync(open.Records, items, DateTimeOffset.UtcNow, cancel).ConfigureAwait(false)).Live.Count();
                    var kept = await Sharing.RecordMigration.FindAsync(open.Records, items, cancel).ConfigureAwait(false);
                    items = Bohm.Runtime.Sharing.RecordLists.Without(items, [.. kept.Lists.Where(l => l.Database is null)]);
                    aside = kept.Stores.Whole;
                }
            }

            records += TableImport.Collections(items).Sum(c => c.Records)
                + ((aside.Count == 0 ? browserStores : BrowserStoreRecords(Path.Combine(into, app.Id, BrowserStores.SnapshotFileName), aside)) ?? 0);
        }

        return (apps, records, shared, notCarried);
    }

    // The page, when it keeps things in IndexedDB; null otherwise.
    private static async Task<byte[]?> KeepsInIndexedDbAsync(AdoptionCatalog catalog, string id, CancellationToken cancel)
    {
        try
        {
            var html = await catalog.ReadHtmlAsync(id, cancel).ConfigureAwait(false);
            return PageCompatibility.OtherStores(System.Text.Encoding.UTF8.GetString(html)).Contains(PageCompatibility.IndexedDb) ? html : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // How many records the mirror of a page's IndexedDB holds; null when there is none.
    private static int? BrowserStoreRecords(string file, IReadOnlyList<string>? except = null)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var mirror = JsonDocument.Parse(File.ReadAllBytes(file));
            return mirror.RootElement.GetProperty("databases").EnumerateArray()
                .Where(d => except is null || !except.Contains(d.GetProperty("name").GetString()))
                .SelectMany(d => d.GetProperty("stores").EnumerateArray()).Sum(s => s.GetProperty("records").GetArrayLength());
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>The tool servers' list without the values of their <c>env</c> and <c>headers</c> — the names stay, so the person sees what to fill in again.</summary>
    private static void CopyToolServersWithoutSecrets(string from, string to)
    {
        if (!File.Exists(from)) return;
        JsonNode? list;
        try
        {
            list = JsonNode.Parse(File.ReadAllBytes(from));
        }
        catch (JsonException)
        {
            return;   // a list this cannot read is not carried rather than carried with its secrets
        }

        static void Blank(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj.ToList())
                    {
                        if (key is "env" or "headers" && value is JsonObject secrets)
                            foreach (var secret in secrets.Select(p => p.Key).ToList()) secrets[secret] = "";
                        else Blank(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array) Blank(item);
                    break;
            }
        }

        Blank(list);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.WriteAllText(to, list?.ToJsonString() ?? "null");
    }

    private static void CopyFile(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
        source.CopyTo(target);
        target.Flush(flushToDisk: true);
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) CopyFile(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.EnumerateDirectories(from)) CopyTree(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    private static async Task<List<BackupFileEntry>> HashTreeAsync(string folder, CancellationToken cancel)
    {
        var files = new List<BackupFileEntry>();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (relative == BackupManifest) continue;
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false));
            files.Add(new BackupFileEntry(relative, stream.Length, hash));
        }

        return files;
    }

    /// <summary>The copy's list when every file it names is there with the same contents and nothing else is — else null.</summary>
    private static async Task<BackupManifestFile?> CheckCopyAsync(string copy, CancellationToken cancel)
    {
        if (await ReadManifestAsync(copy, cancel).ConfigureAwait(false) is not { } manifest) return null;
        List<BackupFileEntry> found;
        try
        {
            found = await HashTreeAsync(copy, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return found.SequenceEqual(manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal)) ? manifest : null;
    }

    private static async Task<BackupManifestFile?> ReadManifestAsync(string copy, CancellationToken cancel)
    {
        try
        {
            await using var stream = File.OpenRead(Path.Combine(copy, BackupManifest));
            return await JsonSerializer.DeserializeAsync(stream, BackupJson.Default.BackupManifestFile, cancel).ConfigureAwait(false) is { Files: not null } m ? m : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The copies in a folder, newest first — folders named as copies are, never anything else the person keeps there.</summary>
    private static IEnumerable<string> Copies(string place) =>
        Directory.EnumerateDirectories(place)
            .Where(d => DateTime.TryParseExact(Path.GetFileName(d)[..Math.Min(BackupNamePattern.Length, Path.GetFileName(d).Length)], BackupNamePattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                        && !Path.GetFileName(d).Contains(".partial-", StringComparison.Ordinal))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal);

    /// <summary>
    /// The copies in a folder this data root made, newest first. A shared folder may hold other people's. A copy from before copies said
    /// who made them is this data root's when it holds one of its applications (their ids are random).
    /// </summary>
    private static async IAsyncEnumerable<(string Copy, BackupManifestFile Manifest)> OwnCopiesAsync(string place, string root,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        var owner = BackupOwner(root, create: false);
        foreach (var copy in Copies(place))
        {
            if (await ReadManifestAsync(copy, cancel).ConfigureAwait(false) is not { } manifest) continue;
            var own = manifest.Owner is { } made
                ? made == owner
                : Directory.Exists(Path.Combine(copy, "adopted"))
                    && Directory.EnumerateDirectories(Path.Combine(copy, "adopted")).Any(app => Directory.Exists(Path.Combine(root, "adopted", Path.GetFileName(app))));
            if (own) yield return (copy, manifest);
        }
    }

    private static string? BackupOwner(string root, bool create)
    {
        var file = Path.Combine(root, BackupOwnerFile);
        if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } known) return known;
        if (!create) return null;
        var made = Guid.NewGuid().ToString("n");
        File.WriteAllText(file, made);
        return made;
    }

    private static async Task PruneBackupsAsync(string place, string root, CancellationToken cancel)
    {
        var own = new List<string>();
        await foreach (var (copy, _) in OwnCopiesAsync(place, root, cancel).ConfigureAwait(false)) own.Add(copy);
        foreach (var old in own.Skip(BackupsKept))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An old copy that cannot go now goes with the next one.
            }
        }
    }

    private static bool IsInside(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpRequest request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancel) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(request.Body, type, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static BackupSummary Summary(string folder, BackupManifestFile manifest) =>
        new(folder, manifest.CreatedAt, manifest.Apps, manifest.Records, manifest.Bytes, manifest.Shared, manifest.NotCarried ?? []);

    private static string RuntimeVersion { get; } =
        typeof(ControlPlane).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    internal sealed record BackupRequest(string? To, IReadOnlyList<string>? With);

    internal sealed record BackupCheckRequest(string? From);

    internal sealed record BackupFileEntry(string Path, long Size, string Sha256);

    // Records: what the copy holds — lists kept under storage keys and the records kept record by record. Shared: applications shared on
    // a company server, whose records are kept there and are not in the copy (they are the owner's again wherever it is restored).
    // NotCarried: applications whose page keeps things in the browser's IndexedDB with no mirror of it in their folder yet.
    // Owner: the data root that made it (BackupOwnerFile).
    internal sealed record BackupManifestFile(string Format, string Version, DateTimeOffset CreatedAt, int Apps, int Records, long Bytes, List<BackupFileEntry> Files, int Shared = 0,
        List<string>? NotCarried = null, string? Owner = null);

    internal sealed record BackupSummary(string Folder, DateTimeOffset CreatedAt, int Apps, int Records, long Bytes, int Shared, IReadOnlyList<string> NotCarried);

    internal sealed record LatestBackup(BackupSummary? Latest);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ControlPlane.BackupRequest))]
[JsonSerializable(typeof(ControlPlane.BackupCheckRequest))]
[JsonSerializable(typeof(ControlPlane.BackupManifestFile))]
[JsonSerializable(typeof(ControlPlane.BackupSummary))]
[JsonSerializable(typeof(ControlPlane.LatestBackup))]
internal sealed partial class BackupJson : JsonSerializerContext;
