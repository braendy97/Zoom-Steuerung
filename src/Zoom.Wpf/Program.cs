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
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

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
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            if (args.Contains("--self-test-zoom-probe")) { ZoomProbe.SelfTest(); return 0; }
            if (args.Contains("--self-test-setup")) { SetupStore.SelfTest(); Task.Run(PairTests).GetAwaiter().GetResult(); return 0; }
            if (args.Contains("--self-test-embedded")) { Task.Run(EmbeddedTest).GetAwaiter().GetResult(); return 0; }
            bool interactive = args.Length == 0 || args.Contains("--setup");
            bool setup = args.Contains("--setup");
            while (true) {
                bool initialPair = false;
                if (interactive) {
                    SetupSelection? choice = null;
                    if (!setup) { try { var role=SetupStore.LastRole(); if (role is not null && SetupStore.Existing(role) is string path) { var c=LanConfig.Load(path); if (role=="client" || SetupStore.LocalAddresses().Contains(c.Address)) choice=new(role,path,false); } } catch { } }
                    if (choice is null) { var dialog=new SetupWindow(); if (dialog.ShowDialog()!=true || dialog.Selection is null) return 0; choice=dialog.Selection; }
                    initialPair=choice.NewServer;
                    args=["--"+choice.Role,"--port=5187","--lan-config="+choice.Path];
                }
                int port=5187; var portArg=args.FirstOrDefault(x=>x.StartsWith("--port="));
                if (portArg!=null && (!int.TryParse(portArg[7..],out port) || port<1024 || port>65535)) throw new ArgumentException("Ungültiger Port.");
                var lanArgs=args.Where(a=>a.StartsWith("--lan-config=",StringComparison.Ordinal)).ToArray();
                if (lanArgs.Length>1) throw new ArgumentException();
                var lan=lanArgs.Length==1?LanConfig.Load(lanArgs[0][13..]):null;
                using var http=lan?.CreateClient(port) ?? new HttpClient(new HttpClientHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(3) };
                if (args.Contains("--self-test")) { SelfTest(http); return 0; }
                if (args.Contains("--self-test-http")) { Task.Run(()=>HttpTest(http)).GetAwaiter().GetResult(); return 0; }
                if (args.Contains("--self-test-pair-http")) { if (lan is null || !IPAddress.IsLoopback(lan.Ip)) throw new InvalidOperationException(); Task.Run(()=>PairHttpTest(lan,port)).GetAwaiter().GetResult(); return 0; }
                if (args.Contains("--self-test-lan")) { if (lan is null) throw new InvalidOperationException(); Task.Run(()=>LanHttpTest(http)).GetAwaiter().GetResult(); return 0; }
                bool server=args.Contains("--server"); if (server && args.Contains("--client")) throw new ArgumentException();
                bool reopen=false; WebApplication? backend=null;
                var pairing=server && lan is not null ? new PairingGate(async (value,ct)=>await app.Dispatcher.InvokeAsync(()=> {
                    if (ct.IsCancellationRequested) return false;
                    return MessageBox.Show($"Vergleichscode auf dem Bedien-PC prüfen:\n\n{value}\n\nNur bei identischem Code und erwartetem Client bestätigen.","Client koppeln",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes && !ct.IsCancellationRequested;
                }).Task) : null;
                try {
                    if (server) {
                        backend=Task.Run(async ()=>{ var b=Zoom.Backend.Backend.Build(port,lan,pairing); try { await b.StartAsync(); return b; } catch { await b.DisposeAsync(); throw; } }).GetAwaiter().GetResult();
                        if (initialPair) pairing?.Open();
                    }
                    if (interactive) SetupStore.SaveRole(server?"server":"client");
                    var window=new ParticipantWindow(http,(server?"Server":"Client")+(lan is null?"":" LAN"),false,
                        ()=>reopen=true, pairing is null?null:()=>{ pairing.Open(); MessageBox.Show($"Server-IP: {lan!.Address}\nKopplung für 2 Minuten freigegeben.","Zoom-Steuerung"); });
                    app.MainWindow=window; window.ShowDialog();
                } catch when (interactive && !setup) { MessageBox.Show("Automatischer Start fehlgeschlagen. Einrichtung erneut öffnen.","Zoom-Steuerung"); reopen=true; }
                finally { if (backend is not null) { Task.Run(async ()=>{ try { await backend.StopAsync(TimeSpan.FromSeconds(3)); } finally { await backend.DisposeAsync(); } }).GetAwaiter().GetResult(); } }
                if (!reopen) return 0;
                interactive=true; setup=true;
            }
        }
        catch (Exception ex)
        {
            if (!args.Any(a=>a.StartsWith("--self-test"))) MessageBox.Show("Programmstart fehlgeschlagen. Konfiguration, IP und Port prüfen. Für Neueinrichtung mit --setup starten.","Zoom-Steuerung",MessageBoxButton.OK,MessageBoxImage.Error);
            else { try { File.WriteAllText(Path.Combine(Path.GetTempPath(),"Zoom-Steuerung-selftest-error.txt"),ex.GetType().Name); } catch { } }
            return 1;
        }
    }
    static async Task PairTests()
    {
        var fp=new string('A',64); var nonce=new string('B',64); var code=PairingGate.Code(fp,nonce);
        Check(code.Length==14,"code shape"); Check(code==PairingGate.Code(fp.ToLowerInvariant(),nonce),"code normalizes"); Check(code!=PairingGate.Code(fp,new string('C',64)),"nonce binding"); Check(code!=PairingGate.Code(new string('C',64),nonce),"cert binding");
        var calls=0; var gate=new PairingGate((v,_)=>{calls++;return Task.FromResult(v==code);});
        Check(!await gate.ApproveAsync(fp,nonce,CancellationToken.None)&&calls==0,"closed gate"); gate.Open(); Check(!await gate.ApproveAsync(fp,"bad",CancellationToken.None)&&calls==0,"malformed nonce");
        Check(await gate.ApproveAsync(fp,nonce,CancellationToken.None)&&calls==1,"approved"); Check(!gate.IsOpen&&!await gate.ApproveAsync(fp,nonce,CancellationToken.None),"one shot");
        var deny=new PairingGate((_,_)=>Task.FromResult(false)); deny.Open(); Check(!await deny.ApproveAsync(fp,nonce,CancellationToken.None),"denied");
        var cancel=new PairingGate((_,_)=>Task.FromResult(true)); cancel.Open(); Check(!await cancel.ApproveAsync(fp,nonce,new CancellationToken(true)),"cancelled");
    }
    static async Task EmbeddedTest()
    {
        var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        await using var backend=Zoom.Backend.Backend.Build(port,null); await backend.StartAsync();
        try { using var http=new HttpClient(new HttpClientHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(3) }; await HttpTest(http); }
        finally { await backend.StopAsync(); }
    }

    static async Task PairHttpTest(LanConfig config,int port)
    {
        string? shown=null; var gate=new PairingGate((value,_)=>Task.FromResult(value==shown));
        await using var backend=Zoom.Backend.Backend.Build(port,config,gate); await backend.StartAsync();
        try {
            bool rejected=false;
            try { await SetupStore.ObtainPair(config.Address,port,_=>{},CancellationToken.None); } catch { rejected=true; }
            Check(rejected,"closed HTTP pairing");
            gate.Open(); var paired=await SetupStore.ObtainPair(config.Address,port,c=>shown=c,CancellationToken.None);
            Check(shown is {Length:14},"display SAS"); Check(paired.Token==config.Token && paired.CertificateSha256==config.CertificateSha256,"paired identity and token");
            using var http=paired.CreateClient(port); var state=await http.GetFromJsonAsync<Snapshot>("api/state"); Check(state is {Mode:"SIMULATION",Screen:2},"paired state");
            rejected=false; try { await SetupStore.ObtainPair(config.Address,port,_=>{},CancellationToken.None); } catch { rejected=true; } Check(rejected,"one-shot HTTP pairing");
        } finally { await backend.StopAsync(); }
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

    public ParticipantWindow(HttpClient http, string mode, bool test, Action? configure = null, Action? allowPair = null)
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
        menu.Items.Add(top);
        if (!test && mode.StartsWith("Server", StringComparison.Ordinal)) { var entry=new MenuItem { Header="Zoom-Diagnose (nur lesen)" }; entry.Click+=(_,_)=>new ZoomProbeWindow { Owner=this }.ShowDialog(); menu.Items.Add(entry); }
        if (configure is not null) { var entry=new MenuItem { Header="Betriebsart / Server-IP ändern" }; entry.Click+=(_,_)=>{configure(); Close();}; menu.Items.Add(entry); }
        if (allowPair is not null) { var entry=new MenuItem { Header="Client koppeln" }; entry.Click+=(_,_)=>allowPair(); menu.Items.Add(entry); }
        settings.ContextMenu = menu; settings.Click += (_, _) => { top.IsChecked = Topmost; menu.PlacementTarget = settings; menu.IsOpen = true; };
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
