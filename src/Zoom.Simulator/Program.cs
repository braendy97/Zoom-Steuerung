using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Net.Http.Json;
using Zoom.Shared;
using System.Text.Json.Serialization;
using System.Security.Authentication;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Zoom.Backend;

internal static class Backend
{
    public static async Task Main(string[] args)
    {
if (args.Contains("--self-test")) { SimulatorTests.Run(); return; }
if (args.Contains("--self-test-lan")) { SimulatorTests.RunLan(); return; }
int port = 5187;
foreach (var arg in args.Where(a => a.StartsWith("--port=")))
    if (!int.TryParse(arg[7..], out port) || port < 1024 || port > 65535)
        throw new ArgumentException("Invalid port");
var lanArgs = args.Where(a => a.StartsWith("--lan-config=", StringComparison.Ordinal)).ToArray();
if (lanArgs.Length > 1) throw new ArgumentException("Nur eine Netzwerkkonfiguration.");
LanConfig? lan = null;
if (lanArgs.Length == 1) { try { lan = LanConfig.Load(lanArgs[0][13..]); } catch { throw new InvalidOperationException("Lokale Netzwerkkonfiguration ungueltig."); } }
if (args.Contains("--self-test-lan-http")) {
    if (lan is null) throw new InvalidOperationException("LAN config required");
    await SimulatorTests.RunLanHttp(lan, port);
    return;
}
await using var app = Build(port, lan, null, true);
await app.RunAsync();
    }
    internal static WebApplication Build(int port, LanConfig? lan, PairingGate? pairing = null, bool serveWeb = false)
    {
var certificate = lan?.LoadCertificate();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
    Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory
});
builder.WebHost.ConfigureKestrel(o => {
    if (lan is null) o.Listen(IPAddress.Loopback, port);
    else o.Listen(lan.Ip, port, listener => listener.UseHttps(https => { https.ServerCertificate = certificate!; https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13; }));
    o.Limits.MaxRequestBodySize = 4096;
});
builder.Logging.ClearProviders();
var app = builder.Build();
if (certificate is not null) app.Lifetime.ApplicationStopped.Register(certificate.Dispose);
var simulator = new Simulator();
if (lan is null && serveWeb) { app.UseDefaultFiles(); app.UseStaticFiles(); }
if (lan is not null) app.Use(async (context, next) => {
    context.Response.Headers.CacheControl = "no-store";
    if (pairing is not null && context.Request.IsHttps && (context.Request.Path == "/api/pair/hello" || context.Request.Path == "/api/pair/request")) { await next(context); return; }
    if (!context.Request.IsHttps || context.Request.Headers.Authorization.Count != 1 || !lan.Authorizes(context.Request.Headers.Authorization[0])) { context.Response.StatusCode = 401; return; }
    await next(context);
});
if (lan is not null && pairing is not null) {
    app.MapGet("/api/pair/hello", (HttpContext ctx) => pairing.IsOpen && ctx.Connection.RemoteIpAddress is { } ip && LanConfig.Allowed(ip) ? Results.NoContent() : Results.NotFound());
    app.MapPost("/api/pair/request", async (PairRequest request, HttpContext ctx) => {
        if (ctx.Connection.RemoteIpAddress is not { } ip || !LanConfig.Allowed(ip)) return Results.NotFound();
        var ok = await pairing.ApproveAsync(lan.CertificateSha256, request.Nonce, ctx.RequestAborted);
        return ok ? Results.Ok(new PairReply(lan.Token)) : Results.StatusCode(403);
    });
}
app.MapGet("/api/state", () => simulator.Snapshot());
app.MapPost("/api/select", (SelectRequest request) => {
    var result = simulator.Select(request.Id, request.ExpectedRevision, request.SessionId);
    return result is null ? Results.Conflict() : Results.Ok(result);
});
// Legacy mutations remain available only in the existing loopback simulator.
if (lan is null) {
app.MapPost("/api/pin", (PinRequest request) => simulator.Pin(request.Id)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
app.MapPost("/api/unpin", () => { simulator.Unpin(); return simulator.Snapshot(); });
app.MapPost("/api/sim/camera", (CameraRequest request) => simulator.SetCamera(request.Id, request.CameraOn)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
app.MapPost("/api/sim/presence", (PresenceRequest request) => simulator.SetPresence(request.Id, request.Present)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
}
return app;
    }
}



record PinRequest(string Id);
record SelectRequest([property: JsonRequired] string? Id, [property: JsonRequired] long ExpectedRevision, [property: JsonRequired] string SessionId);
record CameraRequest(string Id, bool CameraOn);
record PresenceRequest(string Id, bool Present);
record Participant(string Id, string Name, bool CameraOn);
record Snapshot(string Mode, int Screen, string? PinnedId, Participant[] Participants, long Revision, string SessionId);
sealed class Simulator
{
    private readonly object gate = new();
    private readonly Participant[] catalog = [
        new("p1", "Testperson A", true), new("p2", "Testperson B", true),
        new("p3", "Testperson C", true), new("p4", "Testperson D", false),
        new("p5", "Testperson E", false), new("p6", "Testperson F", false)
    ];
    private readonly Dictionary<string, Participant> participants;
    private string? pinned;
    private long revision;
    private readonly string sessionId = Guid.NewGuid().ToString("N");
    public Simulator() => participants = catalog.ToDictionary(p => p.Id);
    public Snapshot Snapshot() { lock (gate) return new("SIMULATION", 2, pinned, participants.Values.ToArray(), revision, sessionId); }
    public Snapshot? Select(string? id, long expectedRevision, string? expectedSession) {
        lock (gate) {
            if (sessionId != expectedSession || revision != expectedRevision) return null;
            if (id is null) Unpin();
            else if (!Pin(id)) return null;
            return Snapshot();
        }
    }
    public bool Pin(string? id) {
        lock (gate) {
            if (id is null || !participants.TryGetValue(id, out var participant) || !participant.CameraOn) return false;
            if (pinned != id) { pinned = id; revision++; } return true;
        }
    }
    public void Unpin() { lock (gate) { if (pinned is not null) { pinned = null; revision++; } } }
    public bool SetCamera(string? id, bool cameraOn) {
        lock (gate) {
            if (id is null || !participants.TryGetValue(id, out var p)) return false;
            if (p.CameraOn == cameraOn) return true;
            participants[id] = p with { CameraOn = cameraOn };
            if (!cameraOn && pinned == id) pinned = null;
            revision++; return true;
        }
    }
    public bool SetPresence(string? id, bool present) {
        lock (gate) {
            var original = catalog.FirstOrDefault(p => p.Id == id);
            if (original is null) return false;
            if (present) {
                if (participants.ContainsKey(original.Id)) return true;
                participants.Add(original.Id, original with { CameraOn = false });
            } else {
                if (!participants.Remove(original.Id)) return true;
                if (pinned == id) pinned = null;
            }
            revision++; return true;
        }
    }
}
static class SimulatorTests
{
    public static async Task RunLanHttp(LanConfig config, int port) {
        int n = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); n++; Console.WriteLine("PASS: " + name); }
        using var http = config.CreateClient(port);
        var state = await http.GetFromJsonAsync<Snapshot>("api/state");
        Check(state is { Mode: "SIMULATION", Screen: 2 }, "pinned TLS and valid token");
        using var old = await http.PostAsJsonAsync("api/pin", new PinRequest("p1"));
        Check(old.StatusCode == HttpStatusCode.NotFound, "legacy mutation unavailable over LAN");
        using var page = await http.GetAsync("");
        Check(page.StatusCode == HttpStatusCode.NotFound, "browser UI not served over LAN");
        using var malformed = await http.PostAsync("api/select", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Check(malformed.StatusCode == HttpStatusCode.BadRequest, "missing command fields denied");
        http.DefaultRequestHeaders.Authorization = null;
        using var noToken = await http.GetAsync("api/state");
        Check(noToken.StatusCode == HttpStatusCode.Unauthorized, "missing token denied");
        var wrong = config.Token[0] == '0' ? '1' : '0';
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", wrong + config.Token[1..]);
        using var badToken = await http.GetAsync("api/state");
        Check(badToken.StatusCode == HttpStatusCode.Unauthorized, "wrong token denied");
        var pin = config.CertificateSha256;
        config.CertificateSha256 = (pin[0] == '0' ? '1' : '0') + pin[1..];
        using var wrongPin = config.CreateClient(port);
        bool rejected = false;
        try { using var response = await wrongPin.GetAsync("api/state"); } catch (HttpRequestException) { rejected = true; }
        config.CertificateSha256 = pin;
        Check(rejected, "wrong TLS pin denied");
        using var plain = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        bool plainDenied = false;
        try { using var response = await plain.GetAsync(new UriBuilder("http", config.Ip.ToString(), port, "api/state").Uri); plainDenied = !response.IsSuccessStatusCode; } catch (HttpRequestException) { plainDenied = true; }
        Check(plainDenied, "cleartext HTTP denied");
        Console.WriteLine($"LAN_HTTP_TESTS={n}/8");
    }
    public static void RunLan() {
        int n = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); n++; Console.WriteLine("PASS: " + name); }
        var s = new Simulator(); var session = s.Snapshot().SessionId; var c = new LanConfig { Token = new string('a',64), CertificateSha256 = new string('b',64) };
        Check(c.Authorizes("Bearer " + new string('a',64)), "token valid");
        Check(!c.Authorizes("Bearer " + new string('b',64)), "token wrong");
        Check(!c.Authorizes(null) && !c.Authorizes("Bearer short"), "token missing or malformed");
        Check(LanConfig.Allowed(IPAddress.Parse("192.168.1.1")) && LanConfig.Allowed(IPAddress.Loopback), "private or loopback");
        Check(!LanConfig.Allowed(IPAddress.Any) && !LanConfig.Allowed(IPAddress.Parse("8.8.8.8")), "wildcard and public denied");
        Check(s.Select("p1",0,session)?.PinnedId == "p1", "versioned pin");
        Check(s.Select(null,0,session) is null && s.Snapshot().PinnedId == "p1", "stale unpin rejected");
        Check(s.Select("p4",1,session) is null && s.Snapshot().PinnedId == "p1", "camera off rejected");
        Check(s.Select(null,1,session)?.PinnedId is null && s.Snapshot().Revision == 2, "versioned unpin");
        Check(s.Select("p1",2,"old-session") is null, "previous session rejected");
        Console.WriteLine($"LAN_SELF_TESTS={n}/10");
    }
    public static void Run() {
        var s = new Simulator(); int n = 0;
        void Check(bool ok, string name) {
            if (!ok) throw new Exception("FAIL: " + name);
            n++; Console.WriteLine("PASS: " + name);
        }
        Check(s.Snapshot().Mode == "SIMULATION", "simulation only");
        Check(s.Snapshot().Screen == 2, "target screen 2");
        Check(s.Snapshot().Participants.Length == 6, "six dummy participants");
        Check(s.Snapshot().Participants.Count(p => p.CameraOn) == 3, "camera on group");
        Check(s.Snapshot().Participants.Count(p => !p.CameraOn) == 3, "camera off group");
        Check(s.Snapshot().PinnedId is null, "initially unpinned");
        Check(s.Pin("p1") && s.Snapshot().PinnedId == "p1", "pin camera on");
        Check(!s.Pin("p4") && s.Snapshot().PinnedId == "p1", "reject camera off");
        Check(!s.Pin("unknown") && s.Snapshot().PinnedId == "p1", "reject unknown id");
        Check(s.Pin("p2") && s.Snapshot().PinnedId == "p2", "replace pin");
        s.Unpin(); Check(s.Snapshot().PinnedId is null, "unpin");
        s.Unpin(); Check(s.Snapshot().PinnedId is null, "idempotent unpin");
        Check(!s.Pin(null), "reject null id");
        var rev = s.Snapshot().Revision;
        Check(s.Pin("p1") && s.Snapshot().Revision == rev + 1, "revision increments");
        Check(s.SetCamera("p1", false) && s.Snapshot().PinnedId is null, "camera off clears pin");
        Check(!s.Pin("p1"), "camera off cannot pin");
        Check(s.SetCamera("p1", true) && s.Pin("p1"), "camera on enables pin");
        Check(s.SetPresence("p1", false) && s.Snapshot().PinnedId is null, "leave clears pin");
        Check(s.Snapshot().Participants.Length == 5 && !s.Pin("p1"), "absent cannot pin");
        Check(!s.SetCamera("p1", true), "absent camera update rejected");
        Check(s.SetPresence("p1", true) && s.Snapshot().Participants.Single(p => p.Id == "p1").CameraOn == false, "rejoin camera off");
        rev = s.Snapshot().Revision;
        Check(s.SetPresence("p1", true) && s.Snapshot().Revision == rev, "idempotent presence");
        Check(!s.SetPresence("unknown", true) && !s.SetCamera(null, true) && s.Snapshot().Revision == rev, "unknown and null rejected");
        Console.WriteLine($"SELF_TESTS={n}/23");
    }
}
