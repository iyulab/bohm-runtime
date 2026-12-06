using System.Text;
using Bohm.Runtime.Adoption;

namespace Bohm.Runtime.Host.Adoption;

/// <summary>
/// What an application keeps in its origin's IndexedDB — the browser's storage, which the runtime does not hold — mirrored into its
/// folder, so a copy of the folder (a backup, an export) carries it:
/// <list type="table">
/// <item><term><c>POST /__bohm/stores</c></term><description>From the application's page (<c>shim.js</c>): its IndexedDB databases as they
/// stand — <c>{ databases: [{ name, version, stores: [{ name, keyPath, autoIncrement, indexes, records: [[key, value]] }] }] }</c>, values
/// in tagged JSON — kept as <c>browser-stores.json</c>, and this computer noted as holding it (<see cref="AdoptionCatalog.BrowserStoresHereFileName"/>).</description></item>
/// <item><term><c>POST /__bohm/stores/restored</c></term><description>From the page that filled this computer's browser storage from the
/// folder's copy: notes this computer as holding it.</description></item>
/// </list>
/// An application whose folder has the copy but not the note (taken in from a copy on another computer) is served, once, a page that
/// fills its databases from the copy and then loads the application — before the application's own code can read an empty store.
/// </summary>
internal static class BrowserStores
{
    public const string Path = "/__bohm/stores";
    public const string RestoredPath = "/__bohm/stores/restored";
    public const string SnapshotFileName = "browser-stores.json";

    /// <summary>A copy that could not be put back into this computer's browser storage, kept aside in the folder (copies carry it).</summary>
    public const string NotRestoredFileName = "browser-stores.not-restored.json";

    /// <summary>The largest mirror taken; a larger one is refused and the earlier one stays.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    private static string Folder(AdoptionCatalog catalog, string appId) => System.IO.Path.GetDirectoryName(catalog.SharingFile(appId))!;

    /// <summary>Whether this computer must fill the application's browser storage from its folder before the application runs.</summary>
    public static bool MustRestore(AdoptionCatalog catalog, string appId)
    {
        var folder = Folder(catalog, appId);
        return File.Exists(System.IO.Path.Combine(folder, SnapshotFileName)) && !File.Exists(System.IO.Path.Combine(folder, AdoptionCatalog.BrowserStoresHereFileName));
    }

    public static async Task HandleAsync(HttpContext context, AdoptionCatalog catalog, string appId)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!PageRequests.IsFromThePage(request))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var folder = Folder(catalog, appId);
        var here = System.IO.Path.Combine(folder, AdoptionCatalog.BrowserStoresHereFileName);
        if (request.Path == RestoredPath)
        {
            // Could not be put back: the copy is kept aside — the page's own mirror will not replace it — and the person is told.
            string? failed = null;
            try
            {
                using var said = await System.Text.Json.JsonDocument.ParseAsync(request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
                if (said.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && said.RootElement.TryGetProperty("failed", out var why))
                    failed = why.ValueKind == System.Text.Json.JsonValueKind.String ? why.GetString() : "failed";
            }
            catch (System.Text.Json.JsonException)
            {
            }

            var snapshot = System.IO.Path.Combine(folder, SnapshotFileName);
            if (failed is not null && File.Exists(snapshot))
            {
                File.Move(snapshot, System.IO.Path.Combine(folder, NotRestoredFileName), overwrite: true);
                (await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false))
                    .AddLoadError("What this application kept in the browser on the other computer could not be put back here: " + failed);
            }

            await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(here, "{}"u8.ToArray(), context.RequestAborted).ConfigureAwait(false);
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        // Not yet filled from a copy taken in here: this page started on an empty store, and its mirror would replace the copy.
        if (MustRestore(catalog, appId))
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            body.Write(buffer, 0, read);
            if (body.Length > MaxBytes)
            {
                response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
        }

        try
        {
            using var parsed = System.Text.Json.JsonDocument.Parse(body.ToArray());
            if (!parsed.RootElement.TryGetProperty("databases", out var databases) || databases.ValueKind != System.Text.Json.JsonValueKind.Array)
                throw new System.Text.Json.JsonException();
        }
        catch (System.Text.Json.JsonException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(System.IO.Path.Combine(folder, SnapshotFileName), body.ToArray(), context.RequestAborted).ConfigureAwait(false);
        if (!File.Exists(here))
            await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(here, "{}"u8.ToArray(), context.RequestAborted).ConfigureAwait(false);
        response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// The page served in place of the application, once, on a computer whose browser storage does not hold the folder's copy yet: it
    /// fills the databases from the copy, notes it, and loads the application.
    /// </summary>
    public static async Task ServeRestorePageAsync(HttpContext context, AdoptionCatalog catalog, string appId)
    {
        var snapshot = await File.ReadAllTextAsync(System.IO.Path.Combine(Folder(catalog, appId), SnapshotFileName), context.RequestAborted).ConfigureAwait(false);
        // Inside a script element: no «<» of the records may end it or open a comment there.
        var script = RestoreScript.Value.Replace("__BOHM_SNAPSHOT__", snapshot.Replace("<", "\\u003c", StringComparison.Ordinal), StringComparison.Ordinal);
        var page = Encoding.UTF8.GetBytes("<!doctype html><meta charset=\"utf-8\"><title></title><script>" + script + "</script>");
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = page.Length;
        if (HttpMethods.IsGet(context.Request.Method)) await context.Response.Body.WriteAsync(page, context.RequestAborted).ConfigureAwait(false);
    }

    private static readonly Lazy<string> RestoreScript = new(() =>
    {
        using var stream = typeof(BrowserStores).Assembly.GetManifestResourceStream("Bohm.Runtime.Host.browser-stores-restore.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
}
