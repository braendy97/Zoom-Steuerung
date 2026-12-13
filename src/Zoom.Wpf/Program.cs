using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Zoom.Shared;

namespace Zoom.Steuerung;

record Participant(string Id, string Name, bool CameraOn);
record Snapshot(string Mode, int Screen, string? PinnedId, Participant[] Participants, long Revision, string SessionId = "");
record PinRequest(string Id);
record SelectRequest(string? Id, long ExpectedRevision, string SessionId);
record WindowSettings(double Width, double Height, double Left, double Top, bool Topmost, bool HideOff);

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        Process? owned = null;
        try
        {
            int port = 5187;
            var portArg = args.FirstOrDefault(x => x.StartsWith("--port="));
            if (portArg != null && (!int.TryParse(portArg[7..], out port) || port < 1024 || port > 65535))
                throw new ArgumentException("Ungültiger Port.");
            var lanArgs = args.Where(a => a.StartsWith("--lan-config=", StringComparison.Ordinal)).ToArray();
            if (lanArgs.Length > 1) throw new ArgumentException("Nur eine Netzwerkkonfiguration.");
            var lanPath = lanArgs.Length == 1 ? LanConfig.LocalPath(lanArgs[0][13..]) : null;
            var lan = lanPath is null ? null : LanConfig.Load(lanPath);
            using var http = lan?.CreateClient(port) ?? new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(3) };
            if (args.Contains("--self-test")) { SelfTest(http); return 0; }
            if (args.Contains("--self-test-http")) { Task.Run(() => HttpTest(http)).GetAwaiter().GetResult(); return 0; }
            if (args.Contains("--self-test-lan")) { if (lan is null) throw new InvalidOperationException("LAN-Konfiguration fehlt."); Task.Run(() => LanHttpTest(http)).GetAwaiter().GetResult(); return 0; }
            bool server = args.Contains("--server");
            if (server && args.Contains("--client")) throw new ArgumentException("Nur einen Modus auswählen.");
            if (server)
            {
                string dll = args.FirstOrDefault(x => x.StartsWith("--backend="))?[10..] ??
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Zoom.Simulator/bin/Release/net10.0/Zoom.Simulator.dll"));
                if (!File.Exists(dll)) throw new FileNotFoundException("Simulator fehlt.");
                var check = new TcpListener(lan?.Ip ?? IPAddress.Loopback, port);
                check.Start(); check.Stop();
                var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(dll); psi.ArgumentList.Add($"--port={port}");
                if (lanPath is not null) psi.ArgumentList.Add($"--lan-config={lanPath}");
                owned = Process.Start(psi) ?? throw new InvalidOperationException("Simulator konnte nicht gestartet werden.");
                // Wait for this loopback simulator before showing controls.
                bool ready = false;
                for (int i = 0; i < 30 && !owned.HasExited; i++)
                {
                    try { var s = http.GetFromJsonAsync<Snapshot>("api/state").GetAwaiter().GetResult(); ready = s?.Mode == "SIMULATION" && s.Screen == 2; if (ready) break; }
                    catch (HttpRequestException) { } catch (TaskCanceledException) { }
                    Thread.Sleep(150);
                }
                if (!ready || owned.HasExited) throw new InvalidOperationException("Simulator nicht erreichbar.");
            }
            return app.Run(new ParticipantWindow(http, (server ? "Server" : "Client") + (lan is null ? "" : " LAN"), false));
        }
        catch (Exception ex)
        {
            if (!args.Any(a => a.StartsWith("--self-test"))) MessageBox.Show(args.Any(a => a.StartsWith("--lan-config=")) ? "Netzwerkstart fehlgeschlagen. Lokale Konfiguration und Zertifikat pruefen." : ex.Message, "Zoom-Steuerung", MessageBoxButton.OK, MessageBoxImage.Error);
            else { try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "Zoom-Steuerung-selftest-error.txt"), args.Any(a => a.StartsWith("--lan-config=")) ? ex.GetType().Name : ex.ToString()); } catch { } }
            return 1;
        }
        finally { if (owned != null) { try { if (!owned.HasExited) { owned.Kill(); owned.WaitForExit(3000); } } catch { } owned.Dispose(); } }
    }

    static void Check(bool value, string name) { if (!value) throw new InvalidOperationException("FAIL: " + name); }
    static void SelfTest(HttpClient http)
    {
        var w = new ParticipantWindow(http, "Client", true);
        var s = new Snapshot("SIMULATION", 2, "b", [new("b","Berta",true), new("a","Anna",true), new("c","Clara",false)], 1);
        w.Accept(s, true);
        Check(w.Width == 200, "default width");
        Check(w.OnList.Children.Count == 2, "camera on count");
        Check(w.OffList.Children.Count == 1, "camera off count");
        Check(w.OnList.Children[0] is Button a && (string)a.Content == "Anna", "alphabetical name button");
        Check(w.OnList.Children[1] is Button b && (string)b.Content == "Berta" && Equals(b.Background, Brushes.DarkGreen), "pinned green");
        Check(w.OffList.Children[0] is TextBlock, "off not pinnable");
        w.SetHideOff(true); Check(w.OffList.Visibility == Visibility.Collapsed, "collapse");
        w.SetHideOff(false); Check(w.OffList.Visibility == Visibility.Visible, "expand");
        w.Accept(s with { PinnedId = null, Revision = 2 }, false);
        Check(w.OnList.Children.OfType<Button>().All(x => !x.IsEnabled), "disconnect lock");
        w.Accept(s with { Participants = [], PinnedId = null, Revision = 3 }, true);
        Check(w.OnList.Children.Count == 0 && w.OffList.Children.Count == 0, "empty list");
    }
    static async Task LanHttpTest(HttpClient http)
    {
        var state = await http.GetFromJsonAsync<Snapshot>("api/state");
        Check(state is { Mode: "SIMULATION", Screen: 2 }, "secure state");
        using var r = await http.PostAsJsonAsync("api/select", new SelectRequest("p1", state!.Revision, state.SessionId));
        r.EnsureSuccessStatusCode(); var next = await r.Content.ReadFromJsonAsync<Snapshot>();
        Check(next?.PinnedId == "p1", "secure pin");
        using var stale = await http.PostAsJsonAsync("api/select", new SelectRequest(null, state.Revision, state.SessionId));
        Check(stale.StatusCode == HttpStatusCode.Conflict, "secure stale revision");
        using var u = await http.PostAsJsonAsync("api/select", new SelectRequest(null, next!.Revision, next.SessionId));
        u.EnsureSuccessStatusCode(); Check((await u.Content.ReadFromJsonAsync<Snapshot>()) is { PinnedId: null }, "secure unpin");
    }
    static async Task HttpTest(HttpClient http)
    {
        var state = await http.GetFromJsonAsync<Snapshot>("api/state");
        Check(state?.Mode == "SIMULATION" && state.Screen == 2 && state.Participants.Length == 6, "state DTO");
        using var r = await http.PostAsJsonAsync("api/pin", new PinRequest("p1"));
        r.EnsureSuccessStatusCode(); Check((await r.Content.ReadFromJsonAsync<Snapshot>())?.PinnedId == "p1", "WPF client pin DTO");
        using var u = await http.PostAsync("api/unpin", null); u.EnsureSuccessStatusCode();
        Check((await u.Content.ReadFromJsonAsync<Snapshot>()) is { PinnedId: null }, "WPF client unpin DTO");
    }
}

sealed class ParticipantWindow : Window
{
    readonly HttpClient http;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly TextBlock status = new() { FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 0, 3, 4) };
    readonly TextBlock onTitle = new() { FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(3, 4, 3, 2), Foreground = Brushes.DarkGreen };
    readonly Button offTitle = new() { FontSize = 11, Padding = new Thickness(3, 1, 3, 1), HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 2) };
    internal StackPanel OnList { get; } = new();
    internal StackPanel OffList { get; } = new();
    readonly string mode;
    readonly bool test;
    readonly string settingsPath;
    Snapshot? state;
    bool online, busy, polling, hideOff, closed;
    long generation;

    public ParticipantWindow(HttpClient http, string mode, bool test)
    {
        this.http = http; this.mode = mode; this.test = test;
        settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zoom-Steuerung", $"window-{mode}.json");
        Title = $"Zoom – {mode}"; Width = 200; Height = 410; MinWidth = 140; MinHeight = 170;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 12;
        var outer = new DockPanel { Margin = new Thickness(5) };
        var head = new DockPanel { LastChildFill = true };
        var settings = new Button { Content = "⋯", Width = 25, Height = 23, ToolTip = "Fensteroptionen" };
        var menu = new ContextMenu(); var top = new MenuItem { Header = "Immer im Vordergrund", IsCheckable = true };
        top.Click += (_, _) => Topmost = top.IsChecked;
        menu.Items.Add(top); settings.ContextMenu = menu; settings.Click += (_, _) => { top.IsChecked = Topmost; menu.PlacementTarget = settings; menu.IsOpen = true; };
        DockPanel.SetDock(settings, Dock.Right); head.Children.Add(settings);
        head.Children.Add(new TextBlock { Text = "Bildschirm 2", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(head, Dock.Top); outer.Children.Add(head);
        DockPanel.SetDock(status, Dock.Top); outer.Children.Add(status);
        var list = new StackPanel(); list.Children.Add(onTitle); list.Children.Add(OnList); list.Children.Add(offTitle); list.Children.Add(OffList);
        outer.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = outer; offTitle.Click += (_, _) => SetHideOff(!hideOff);
        if (!test) LoadSettings();
        Render();
        timer.Tick += async (_, _) => await Poll();
        Loaded += async (_, _) => { if (!test) { timer.Start(); await Poll(); } };
        Closed += (_, _) => { closed = true; timer.Stop(); if (!test) SaveSettings(); };
    }
    internal void SetHideOff(bool value) { hideOff = value; RenderOffHeader(); }
    void RenderOffHeader() { offTitle.Content = $"{(hideOff ? "▸" : "▾")} Kamera aus ({state?.Participants.Count(p => !p.CameraOn) ?? 0})"; OffList.Visibility = hideOff ? Visibility.Collapsed : Visibility.Visible; }
    internal void Accept(Snapshot next, bool connected) { state = next; online = connected; Render(); }
    void Render()
    {
        status.Text = online ? $"SIMULATION · {mode}" : "Keine Verbindung – gesperrt";
        status.Foreground = online ? Brushes.DimGray : Brushes.DarkRed;
        var people = state?.Participants ?? [];
        onTitle.Text = $"Kamera an ({people.Count(p => p.CameraOn)})";
        OnList.Children.Clear(); OffList.Children.Clear();
        foreach (var p in people.OrderBy(p => p.Name, StringComparer.Create(CultureInfo.GetCultureInfo("de-DE"), true)).ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            if (p.CameraOn)
            {
                bool active = state?.PinnedId == p.Id;
                var b = new Button { Content = p.Name, ToolTip = p.Name, MinHeight = 25, Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 1, 0, 1), HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = active ? Brushes.DarkGreen : Brushes.WhiteSmoke, Foreground = active ? Brushes.White : Brushes.Black, IsEnabled = online && !busy };
                b.Click += async (_, _) => await Act(p.Id, active);
                OnList.Children.Add(b);
            }
            else OffList.Children.Add(new TextBlock { Text = p.Name, ToolTip = p.Name, Foreground = Brushes.Gray, Margin = new Thickness(4, 3, 4, 3), TextTrimming = TextTrimming.CharacterEllipsis });
        }
        RenderOffHeader();
    }
    static bool Valid(Snapshot? s) => s is { Mode: "SIMULATION", Screen: 2, Participants: not null } && !string.IsNullOrEmpty(s.SessionId);
    async Task Poll()
    {
        if (closed || busy || polling) return;
        polling = true; long epoch = generation;
        try { var next = await http.GetFromJsonAsync<Snapshot>("api/state"); if (!Valid(next)) throw new InvalidDataException(); if (!closed && !busy && epoch == generation && (!online || state?.Revision != next!.Revision || state?.SessionId != next!.SessionId)) Accept(next!, true); }
        catch { if (!closed && !busy && epoch == generation && online) { online = false; Render(); } }
        finally { polling = false; }
    }
    async Task Act(string id, bool active)
    {
        if (closed || !online || busy) return;
        generation++; busy = true; Render();
        try
        {
            var current = state ?? throw new InvalidDataException();
            using var r = await http.PostAsJsonAsync("api/select", new SelectRequest(active ? null : id, current.Revision, current.SessionId));
            r.EnsureSuccessStatusCode(); var next = await r.Content.ReadFromJsonAsync<Snapshot>();
            if (!Valid(next)) throw new InvalidDataException(); if (!closed) Accept(next!, true);
        }
        catch { online = false; }
        finally { busy = false; if (!closed) Render(); }
    }
    void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            var s = JsonSerializer.Deserialize<WindowSettings>(File.ReadAllText(settingsPath)); if (s == null) return;
            if (double.IsFinite(s.Width) && s.Width >= MinWidth && s.Width <= 2000) Width = s.Width;
            if (double.IsFinite(s.Height) && s.Height >= MinHeight && s.Height <= 2000) Height = s.Height;
            if (double.IsFinite(s.Left) && double.IsFinite(s.Top) && s.Left >= SystemParameters.VirtualScreenLeft && s.Top >= SystemParameters.VirtualScreenTop && s.Left + 40 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth && s.Top + 40 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
            { WindowStartupLocation = WindowStartupLocation.Manual; Left = s.Left; Top = s.Top; }
            Topmost = s.Topmost; hideOff = s.HideOff;
        }
        catch { }
    }
    void SaveSettings()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!); var r = RestoreBounds; File.WriteAllText(settingsPath, JsonSerializer.Serialize(new WindowSettings(r.Width, r.Height, r.Left, r.Top, Topmost, hideOff))); } catch { }
    }
}
