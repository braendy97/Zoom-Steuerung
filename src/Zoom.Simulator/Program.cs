using System.Net;

if (args.Contains("--self-test")) { SimulatorTests.Run(); return; }
int port = 5187;
foreach (var arg in args.Where(a => a.StartsWith("--port=")))
    if (!int.TryParse(arg[7..], out port) || port < 1024 || port > 65535)
        throw new ArgumentException("Invalid port");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
    Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory
});
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
var app = builder.Build();
var simulator = new Simulator();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/state", () => simulator.Snapshot());
app.MapPost("/api/pin", (PinRequest request) => simulator.Pin(request.Id)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
app.MapPost("/api/unpin", () => { simulator.Unpin(); return simulator.Snapshot(); });
app.MapPost("/api/sim/camera", (CameraRequest request) => simulator.SetCamera(request.Id, request.CameraOn)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
app.MapPost("/api/sim/presence", (PresenceRequest request) => simulator.SetPresence(request.Id, request.Present)
    ? Results.Ok(simulator.Snapshot()) : Results.BadRequest(new { error = "Nicht verfügbar" }));
app.Run();

record PinRequest(string Id);
record CameraRequest(string Id, bool CameraOn);
record PresenceRequest(string Id, bool Present);
record Participant(string Id, string Name, bool CameraOn);
record Snapshot(string Mode, int Screen, string? PinnedId, Participant[] Participants, long Revision);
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
    public Simulator() => participants = catalog.ToDictionary(p => p.Id);
    public Snapshot Snapshot() { lock (gate) return new("SIMULATION", 2, pinned, participants.Values.ToArray(), revision); }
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
