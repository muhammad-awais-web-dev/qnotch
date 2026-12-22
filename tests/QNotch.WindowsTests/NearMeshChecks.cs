using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using QNotch.Modules;
using QNotch.Modules.NearMesh;

/// <summary>NearMesh local API: discovery safety, bearer requests, parsing and module defaults. No NearMesh needed.</summary>
static class NearMeshChecks
{
    public static void Deterministic()
    {
        var discovery = NearMeshClient.ParseDiscovery(
            """{"version":1,"baseUrl":"http://127.0.0.1:47843/api/v1","token":"secret","pid":42,"app":"NearMesh"}""");
        Require(discovery.BaseUrl.ToString() == "http://127.0.0.1:47843/api/v1/" && discovery.Token == "secret");
        Require(Throws(() => NearMeshClient.ParseDiscovery(
            """{"version":1,"baseUrl":"http://192.168.1.2:47843/api/v1","token":"secret","app":"NearMesh"}""")));
        Require(Throws(() => NearMeshClient.ParseDiscovery(
            """{"version":1,"baseUrl":"https://127.0.0.1:47843/api/v1","token":"secret","app":"NearMesh"}""")));
        Require(Throws(() => NearMeshClient.ParseDiscovery(
            """{"version":2,"baseUrl":"http://127.0.0.1:47843/api/v1","token":"secret","app":"NearMesh"}""")));

        using (var doc = JsonDocument.Parse("""
            {"devices":[
              {"deviceId":"b","displayName":"Beta","nickname":"","platform":"windows","online":false,"presence":"offline","trusted":true,"blocked":false},
              {"deviceId":"a","displayName":"Alpha","nickname":"Phone","platform":"android","online":true,"presence":"online","trusted":true,"blocked":false},
              {"deviceId":"c","displayName":"Blocked","platform":"linux","online":true,"presence":"online","trusted":false,"blocked":true},
              {"displayName":"No id","online":true}
            ]}
            """))
        {
            var devices = NearMeshClient.ParseDevices(doc.RootElement);
            Require(devices.Select(d => d.Id).SequenceEqual(["a", "b"]));
            Require(devices[0].Name == "Phone" && devices.All(d => d.Trusted && !d.Blocked));
        }

        using (var doc = JsonDocument.Parse("""
            {"queuedOffline":true,"transfers":[
              {"transferId":"t1","fileName":"a.txt","status":"queued","bytesTransferred":0,"fileSizeBytes":10},
              {"transferId":"t2","fileName":"b.txt","status":"completed","bytesTransferred":5,"fileSizeBytes":5}
            ]}
            """))
        {
            var result = NearMeshClient.ParseSendResult(doc.RootElement);
            Require(result.QueuedOffline && result.Transfers.Count == 2);
            Require(!result.Transfers[0].IsTerminal && result.Transfers[1].IsTerminal);
        }

        var dir = Path.Combine(Path.GetTempPath(), "qnotch-nearmesh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "local-api.json");
            File.WriteAllText(path,
                """{"version":1,"baseUrl":"http://127.0.0.1:47843/api/v1","token":"secret","pid":42,"app":"NearMesh"}""");
            var handler = new FakeHandler();
            using var client = new NearMeshClient(path, handler);
            var devices = client.GetDevicesAsync(default).GetAwaiter().GetResult();
            Require(devices.Count == 1 && handler.Authorization == "Bearer secret");
            Require(handler.LastUri == "http://127.0.0.1:47843/api/v1/devices");
            var sent = client.SendAsync("a", [@"C:\Docs\a.txt", @"C:\Docs\Folder"], default).GetAwaiter().GetResult();
            Require(sent.Transfers.Count == 1 && handler.LastBody.Contains("\"to\":\"a\""));
            client.CancelAsync("t/1", default).GetAwaiter().GetResult();
            Require(handler.LastUri.EndsWith("/transfers/t%2F1/cancel"));

            handler.Status = HttpStatusCode.Unauthorized;
            try
            {
                client.GetDevicesAsync(default).GetAwaiter().GetResult();
                Require(false);
            }
            catch (NearMeshException ex) { Require(ex.Availability == NearMeshAvailability.Unauthorized); }

            File.Delete(path);
            try
            {
                client.GetDevicesAsync(default).GetAwaiter().GetResult();
                Require(false);
            }
            catch (NearMeshException ex) { Require(ex.Availability == NearMeshAvailability.NotRunning); }
        }
        finally { Directory.Delete(dir, true); }

        var info = ModuleList.All.Single(m => m.Id == "nearmesh");
        var gs = new QNotch.Core.GeneralSettings();
        Require(!info.DefaultEnabled && !info.IsEnabled(gs));
        Require(ModuleList.TourGroups.Count(g => g.Ids.Contains("nearmesh")) == 1);
        info.SetEnabled(gs, true);
        Require(info.IsEnabled(gs) && gs.LocalEnabledModules.Contains("nearmesh"));
    }

    sealed class FakeHandler : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Authorization = "";
        public string LastUri = "";
        public string LastBody = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Authorization = request.Headers.Authorization?.ToString() ?? "";
            LastUri = request.RequestUri!.ToString();
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var body = LastUri.EndsWith("/devices")
                ? """{"devices":[{"deviceId":"a","displayName":"Phone","platform":"android","online":true,"presence":"online","trusted":true,"blocked":false}]}"""
                : LastUri.EndsWith("/transfers") && request.Method == HttpMethod.Post
                    ? """{"queuedOffline":false,"transfers":[{"transferId":"t1","fileName":"a.txt","status":"sending","bytesTransferred":1,"fileSizeBytes":10}]}"""
                    : "{}";
            return new HttpResponseMessage(Status) { Content = new StringContent(body) };
        }
    }

    static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (NearMeshException) { return true; }
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}
