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
app.Run();

record PinRequest(string Id);
record Participant(string Id, string Name, bool CameraOn);
record Snapshot(string Mode, int Screen, string? PinnedId, Participant[] Participants);
sealed class Simulator
{
    private readonly object gate = new();
    private readonly Participant[] participants = [
        new("p1", "Testperson A", true), new("p2", "Testperson B", true),
        new("p3", "Testperson C", true), new("p4", "Testperson D", false),
        new("p5", "Testperson E", false), new("p6", "Testperson F", false)
    ];
    private string? pinned;
    public Snapshot Snapshot() { lock (gate) return new("SIMULATION", 2, pinned, participants.ToArray()); }
    public bool Pin(string? id) {
        lock (gate) {
            if (!participants.Any(p => p.Id == id && p.CameraOn)) return false;
            pinned = id; return true;
        }
    }
    public void Unpin() { lock (gate) pinned = null; }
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
        Console.WriteLine($"SELF_TESTS={n}/13");
    }
}
