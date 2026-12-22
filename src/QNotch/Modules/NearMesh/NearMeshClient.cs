using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QNotch.Modules.NearMesh;

public enum NearMeshAvailability { Loading, NotRunning, Unauthorized, Ready }

public sealed record NearMeshDevice(
    string Id, string Name, string Platform, bool Online, string Presence, bool Trusted, bool Blocked,
    string AvatarKind = "preset", string AvatarId = "", string AvatarAccent = "#F97316",
    IReadOnlyList<string>? AvatarShapes = null, string AvatarColor = "", string AvatarImage = "");

public sealed record NearMeshTransfer(
    string Id, string FileName, string Status, long BytesTransferred, long FileSizeBytes)
{
    public bool IsTerminal => NearMeshClient.IsTerminal(Status);
    public bool IsFailure => Status.ToLowerInvariant() is "failed" or "declined" or "cancelled" or "canceled" or "error";
}

public sealed record NearMeshSendResult(IReadOnlyList<NearMeshTransfer> Transfers, bool QueuedOffline);

public sealed class NearMeshException(string message, NearMeshAvailability? availability = null) : Exception(message)
{
    public NearMeshAvailability? Availability { get; } = availability;
}

internal sealed record NearMeshDiscovery(Uri BaseUrl, string Token);

/// <summary>
/// Talks to NearMesh over its opt-in loopback API. The discovery file is re-read for every
/// request so enabling, disabling, restarting, or rotating the token in NearMesh is picked
/// up without restarting QNotch. The token is only ever sent to a loopback HTTP endpoint.
/// </summary>
public sealed class NearMeshClient : IDisposable
{
    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);
    readonly HttpClient _http;
    readonly string _discoveryPath;
    readonly bool _ownsHttp;

    public NearMeshClient() : this(DefaultDiscoveryPath(), null) { }

    internal NearMeshClient(string discoveryPath, HttpMessageHandler? handler)
    {
        _discoveryPath = discoveryPath;
        _ownsHttp = handler is null;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    internal static string DefaultDiscoveryPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NearMesh", "local-api.json");

    public async Task<IReadOnlyList<NearMeshDevice>> GetDevicesAsync(CancellationToken ct)
    {
        using var doc = await SendJsonAsync(HttpMethod.Get, "devices", null, ct).ConfigureAwait(false);
        return ParseDevices(doc.RootElement);
    }

    public async Task<NearMeshSendResult> SendAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { to = deviceId, files = paths });
        using var doc = await SendJsonAsync(HttpMethod.Post, "transfers", body, ct).ConfigureAwait(false);
        return ParseSendResult(doc.RootElement);
    }

    public async Task<IReadOnlyList<NearMeshTransfer>> GetTransfersAsync(CancellationToken ct)
    {
        using var doc = await SendJsonAsync(HttpMethod.Get, "transfers", null, ct).ConfigureAwait(false);
        return ParseTransfers(doc.RootElement);
    }

    public async Task CancelAsync(string transferId, CancellationToken ct)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Post, $"transfers/{Uri.EscapeDataString(transferId)}/cancel", "{}", ct).ConfigureAwait(false);
    }

    async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, string? body, CancellationToken ct)
    {
        var discovery = ReadDiscovery(_discoveryPath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(QueryTimeout);
        using var req = new HttpRequestMessage(method, new Uri(discovery.BaseUrl, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new NearMeshException(
                "NearMesh is not answering. Start NearMesh and turn on Settings, QNotch local API.",
                NearMeshAvailability.NotRunning);
        }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new NearMeshException(
                    "NearMesh refused QNotch. Turn Settings, QNotch local API off and on in NearMesh, then refresh.",
                    NearMeshAvailability.Unauthorized);
            if (!res.IsSuccessStatusCode)
                throw new NearMeshException(ErrorMessage(text, res.StatusCode));
            if (string.IsNullOrWhiteSpace(text)) text = "{}";
            try { return JsonDocument.Parse(text); }
            catch (JsonException) { throw new NearMeshException("NearMesh sent an answer QNotch does not understand."); }
        }
    }

    internal static NearMeshDiscovery ReadDiscovery(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NearMeshException(
                "Start NearMesh and turn on Settings, QNotch local API.",
                NearMeshAvailability.NotRunning);
        }
        return ParseDiscovery(text);
    }

    internal static NearMeshDiscovery ParseDiscovery(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : 0;
            var app = Str(root, "app");
            var token = Str(root, "token");
            var rawUrl = Str(root, "baseUrl");
            if (version != 1 || !app.Equals("NearMesh", StringComparison.OrdinalIgnoreCase) ||
                token.Length == 0 || !Uri.TryCreate(rawUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUrl) ||
                baseUrl.Scheme != Uri.UriSchemeHttp || !baseUrl.IsLoopback || baseUrl.UserInfo.Length > 0)
                throw InvalidDiscovery();
            return new NearMeshDiscovery(baseUrl, token);
        }
        catch (NearMeshException) { throw; }
        catch { throw InvalidDiscovery(); }
    }

    static NearMeshException InvalidDiscovery() => new(
        "NearMesh local API discovery is not valid. Turn Settings, QNotch local API off and on in NearMesh.",
        NearMeshAvailability.Unauthorized);

    internal static IReadOnlyList<NearMeshDevice> ParseDevices(JsonElement root)
    {
        if (!root.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array) return [];
        var list = new List<NearMeshDevice>();
        foreach (var d in devices.EnumerateArray())
        {
            var id = Str(d, "deviceId");
            if (id.Length == 0) continue;
            var name = Str(d, "nickname");
            if (name.Length == 0) name = Str(d, "displayName");
            if (name.Length == 0) name = "NearMesh device";
            // QNotch is a quick-send surface: only paired devices that can
            // receive files are shown. Unpaired and blocked devices stay in
            // NearMesh itself, where pairing and blocking are managed.
            if (!Bool(d, "trusted") || Bool(d, "blocked")) continue;
            var shapes = d.TryGetProperty("avatarShapes", out var shapeArray) && shapeArray.ValueKind == JsonValueKind.Array
                ? shapeArray.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                : [];
            list.Add(new NearMeshDevice(
                id, name, Str(d, "platform"), Bool(d, "online"), Str(d, "presence"),
                true, false, Str(d, "avatarKind"), Str(d, "resolvedAvatarId"),
                Str(d, "avatarAccent"), shapes, Str(d, "avatarColor"), Str(d, "avatarImage")));
        }
        return list
            .OrderByDescending(d => d.Online)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static NearMeshSendResult ParseSendResult(JsonElement root) =>
        new(ParseTransfers(root), Bool(root, "queuedOffline"));

    internal static IReadOnlyList<NearMeshTransfer> ParseTransfers(JsonElement root)
    {
        if (!root.TryGetProperty("transfers", out var transfers) || transfers.ValueKind != JsonValueKind.Array) return [];
        var list = new List<NearMeshTransfer>();
        foreach (var t in transfers.EnumerateArray())
        {
            var id = Str(t, "transferId");
            if (id.Length == 0) continue;
            list.Add(new NearMeshTransfer(
                id, Str(t, "fileName"), Str(t, "status"), Long(t, "bytesTransferred"), Long(t, "fileSizeBytes")));
        }
        return list;
    }

    internal static bool IsTerminal(string status) => status.ToLowerInvariant() is
        "completed" or "complete" or "delivered" or "read" or "failed" or "declined" or
        "cancelled" or "canceled" or "error";

    static string ErrorMessage(string text, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var message = Str(doc.RootElement, "error");
            if (message.Length == 0) message = Str(doc.RootElement, "message");
            if (message.Length > 0) return message.Length <= 200 ? message : message[..200];
        }
        catch { }
        return $"NearMesh answered {(int)status}.";
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
