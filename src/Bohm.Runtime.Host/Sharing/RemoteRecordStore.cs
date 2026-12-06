using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// The records of an application shared on a company server, read and written there as its owner (the owner's key): the page on
/// this computer talks to this runtime, which passes its calls on.
/// </summary>
/// <remarks>What it hears is kept in <paramref name="mirror"/>, when given, for a page opened while the server does not answer.</remarks>
internal sealed class RemoteRecordStore(IHttpClientFactory clients, string address, string ownerKey, string slug, RecordMirror? mirror = null) : IRecordStore
{
    /// <summary>The HTTP client for records: long enough for a reader waiting for news.</summary>
    public const string ClientName = "company-server-records";

    public async Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default)
    {
        using var request = Request(HttpMethod.Get, $"?since={since}&wait={(int)wait.TotalSeconds}");
        var page = RecordsEndpoint.ParsePage(await SendAsync(request, cancel).ConfigureAwait(false));
        if (mirror is not null) await mirror.TakeAsync(since, page, CancellationToken.None).ConfigureAwait(false);
        return page;
    }

    public async Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancel = default)
    {
        using var request = Request(HttpMethod.Post, "");
        request.Headers.Add("X-Bohm-Request", "1");
        request.Content = new StringContent(RecordsEndpoint.WriteJson(write).ToJsonString(), Encoding.UTF8, "application/json");
        var result = RecordsEndpoint.ParseResult(await SendAsync(request, cancel).ConfigureAwait(false));
        if (mirror is not null) await mirror.TakeAsync(result, CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private HttpRequestMessage Request(HttpMethod method, string query)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(address), $"/__share/v1/apps/{slug}/records{query}"));
        request.Headers.Add(CompanyServer.OwnerHeader, ownerKey);
        return request;
    }

    private async Task<JsonObject> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        using var client = clients.CreateClient(ClientName);
        using var response = await client.SendAsync(request, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("The server refused the write as malformed.");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"The company server answered {(int)response.StatusCode}.", null, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false)) as JsonObject
            ?? throw new HttpRequestException("The company server's answer is not records.");
    }
}
