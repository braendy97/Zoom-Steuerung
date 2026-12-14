using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Zoom.Steuerung;

// Read-only reconnaissance. Provider strings are inspected in memory, never exported.
internal static class ZoomProbe
{
    const int MaxNodes = 1800, MaxDepth = 35, MaxHints = 180;
    static int running;
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    internal static readonly string[] Stages = ["Teilnehmerliste", "Videomenü", "Pin-Untermenü", "Pin bereits gesetzt"];
    static readonly (string Tag, string Pattern)[] Signals = [
        ("PARTICIPANTS", @"^(teilnehmer(?:liste)?|participants?(?: list)?)(?:\s*\(\d+\))?$"),
        ("PIN", @"^(anheften|anpinnen|pin(?: video)?|video anheften|fixieren)$"),
        ("UNPIN", @"^(anheftung (?:aufheben|entfernen)|pin entfernen|unpin(?: video)?|remove pin|fixierung aufheben)$"),
        ("SCREEN_2", @"^(?:(?:an|auf) (?:dem |den )?)?(?:zweite[rmns]? (?:bildschirm|monitor)|(?:bildschirm|monitor) 2|second (?:screen|monitor|display)|(?:screen|monitor|display) 2)(?: anheften)?$|^(?:pin to|pin on) (?:the )?second (?:screen|monitor|display)$"),
        ("CAMERA_ON", @"^(?:video (?:an|ein|on|gestartet)|kamera (?:an|ein|on)|camera on|video (?:beenden|stoppen)|stop video)$"),
        ("CAMERA_OFF", @"^(?:video (?:aus|off|gestoppt)|kamera (?:aus|off)|camera off|start video|video starten)$"),
        ("MORE", @"^(mehr|weitere optionen|more(?: options)?)$")
    ];
    internal static string[] Classify(params string?[] values) => Signals.Where(s => values.Any(v => v is {Length: > 0 and <= 200} && Regex.IsMatch(v.Trim(), s.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))).Select(s => s.Tag).ToArray();
    internal static string SafeType(int type) => type >= 50000 && type <= 50040 ? type.ToString(System.Globalization.CultureInfo.InvariantCulture) : "OTHER";
    internal static string Stage(int n) => n >= 0 && n < Stages.Length ? new[]{"PARTICIPANTS","VIDEO_MENU","PIN_SUBMENU","PIN_SET"}[n] : "UNKNOWN";
    internal static bool MayWriteZoom => false;
    internal static Task<string> Start(int stage)
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) throw new InvalidOperationException("Diagnose läuft bereits.");
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() => {
            try { result.TrySetResult(Capture(stage)); }
            catch (Exception) { result.TrySetResult("MODE=READ_ONLY\nSTAGE="+Stage(stage)+"\nSTATUS=PROVIDER_ERROR\nZOOM_ACTIONS=NO\nRAW_DATA_EXPORTED=NO\n"); }
            finally { Interlocked.Exchange(ref running, 0); }
        }) { IsBackground = true, Name = "Zoom read-only UIA" };
        try { worker.SetApartmentState(ApartmentState.MTA); worker.Start(); }
        catch { Interlocked.Exchange(ref running, 0); throw; }
        return result.Task;
    }
    static string Capture(int stage)
    {
        var report = new StringBuilder();
        report.AppendLine("=== ZS04-A ZOOM UIA READ ONLY ===");
        report.AppendLine("TIME="+DateTimeOffset.Now.ToString("o")); report.AppendLine("MODE=READ_ONLY"); report.AppendLine("STAGE="+Stage(stage));
        report.AppendLine("DISPLAY_COUNT="+GetSystemMetrics(80));
        var pids = new HashSet<int>(); var versions = new HashSet<string>();
        using var self=Process.GetCurrentProcess();
        foreach (var proc in Process.GetProcessesByName("Zoom")) using (proc) {
            try { if (proc.SessionId!=self.SessionId) continue; pids.Add(proc.Id); var v=proc.MainModule?.FileVersionInfo.ProductVersion; if(v is not null && Regex.IsMatch(v,@"^\d+(?:\.\d+){1,5}$")) versions.Add(v); } catch { }
        }
        report.AppendLine("ZOOM_PROCESS_COUNT="+pids.Count);
        foreach(var v in versions.Order()) report.AppendLine("ZOOM_VERSION="+v);
        var q = new Queue<(AutomationElement Element, int Depth, string Path)>();
        var watch=Stopwatch.StartNew(); bool truncated=false; int errors=0, visited=0, top=0, hints=0;
        var counts = Signals.ToDictionary(s=>s.Tag,_=>0); var types = new SortedDictionary<string,int>();
        var walker=TreeWalker.RawViewWalker;
        if (pids.Count>0) {
            var windows=AutomationElement.RootElement.FindAll(TreeScope.Children,System.Windows.Automation.Condition.TrueCondition);
            foreach(AutomationElement win in windows) { if(watch.Elapsed.TotalSeconds>=8){truncated=true;break;} try { if(pids.Contains(win.Current.ProcessId)){ if(q.Count>=MaxNodes){truncated=true;break;} q.Enqueue((win,0,(top++).ToString())); } } catch { errors++; } }
        }
        while(q.Count>0) {
            if(visited>=MaxNodes || watch.Elapsed.TotalSeconds>=8){truncated=true;break;}
            var (el,depth,path)=q.Dequeue(); visited++;
            try {
                var c=el.Current; if(!pids.Contains(c.ProcessId)) continue;
                string type=SafeType(c.ControlType.Id); types[type]=types.GetValueOrDefault(type)+1;
                var tags=Classify(c.Name,c.HelpText,c.ItemStatus,c.ItemType);
                foreach(var tag in tags) counts[tag]++;
                if(tags.Length>0 && hints++<MaxHints) {
                    var patterns=el.GetSupportedPatterns();
                    string flags=string.Join(",",new[]{(InvokePattern.Pattern,"INVOKE"),(ExpandCollapsePattern.Pattern,"EXPAND"),(SelectionItemPattern.Pattern,"SELECT"),(TogglePattern.Pattern,"TOGGLE")}.Where(p=>patterns.Contains(p.Item1)).Select(p=>p.Item2));
                    report.AppendLine($"HINT PATH={path} TYPE={type} TAG={string.Join(",",tags)} PATTERNS={flags}");
                }
                if(depth>=MaxDepth){if(walker.GetFirstChild(el)!=null)truncated=true;continue;}
                int i=0; var child=walker.GetFirstChild(el);
                while(child!=null){if(visited+q.Count>=MaxNodes || watch.Elapsed.TotalSeconds>=8){truncated=true;break;} q.Enqueue((child,depth+1,path+"."+i++));child=walker.GetNextSibling(child);}
            } catch { errors++; }
        }
        report.AppendLine("UIA_TOPLEVEL="+top); report.AppendLine("UIA_VISITED="+visited); report.AppendLine("UIA_ERRORS="+errors); report.AppendLine("UIA_TRUNCATED="+(truncated||hints>MaxHints));
        foreach(var t in types) report.AppendLine("UIA_TYPE_"+t.Key+"="+t.Value);
        foreach(var t in counts) report.AppendLine("UIA_HINT_"+t.Key+"="+t.Value);
        report.AppendLine("HINTS_ARE_NOT_FUNCTIONAL_PROOF=YES"); report.AppendLine("PARTICIPANT_LIST_VERIFIED=NO"); report.AppendLine("PIN_ACTION_VERIFIED=NO"); report.AppendLine("ZOOM_ACTIONS=NO"); report.AppendLine("RAW_DATA_EXPORTED=NO"); report.AppendLine("STATUS="+(top==0?"NO_ZOOM_UI":truncated||errors>0?"PARTIAL":"INVENTORY_ONLY"));
        return report.ToString();
    }
    internal static (string Path, bool Synced) Save(string report)
    {
        var local=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Zoom-Steuerung","Ergebnisse"); Directory.CreateDirectory(local);
        var name="ZS04-A-UIA-"+DateTime.Now.ToString("yyyyMMdd-HHmmssfff")+"-"+Guid.NewGuid().ToString("N")[..8]+"-Ergebnis.txt";
        var path=Path.Combine(local,name); File.WriteAllText(path,report,new UTF8Encoding(false));
        try {
            var dirs=DriveInfo.GetDrives().Select(d=>Path.Combine(d.RootDirectory.FullName,"Meine Ablage","ChatGPT-Arbeitsbereich","Zoom-Steuerung","Ergebnisse")).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(dirs.Length==1){var dest=Path.Combine(dirs[0],name);File.Copy(path,dest,false);return(path,SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(dest))));}
        } catch { }
        return(path,false);
    }
    internal static void SelfTest()
    {
        void Check(bool v){if(!v)throw new InvalidOperationException("Zoom probe self-test failed.");}
        Check(Classify("Teilnehmer (3)").SequenceEqual(new[]{"PARTICIPANTS"}));
        Check(Classify("Participants list").Contains("PARTICIPANTS"));
        Check(Classify("Pin").SequenceEqual(new[]{"PIN"}));
        Check(Classify("Remove pin").SequenceEqual(new[]{"UNPIN"}));
        Check(Classify("Auf dem zweiten Bildschirm anheften").SequenceEqual(new[]{"SCREEN_2"}));
        Check(Classify("Pin to second screen").SequenceEqual(new[]{"SCREEN_2"}));
        Check(Classify("Stop video").SequenceEqual(new[]{"CAMERA_ON"}));
        Check(Classify("Kamera aus").SequenceEqual(new[]{"CAMERA_OFF"}));
        Check(Classify("More options").SequenceEqual(new[]{"MORE"}));
        Check(Classify("Testperson Pin", "Meeting 12345", new string('X',201), null).Length==0);
        Check(SafeType(-1)=="OTHER"&&SafeType(50000)=="50000"&&Stage(-1)=="UNKNOWN");
        Check(!MayWriteZoom);
    }
}

internal sealed class ZoomProbeWindow : Window
{
    public ZoomProbeWindow()
    {
        Title="Zoom-Diagnose – nur lesen"; Width=460; Height=330; MinWidth=380; MinHeight=280; WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var panel=new StackPanel{Margin=new Thickness(14)}; Content=panel;
        panel.Children.Add(new TextBlock{Text="Nur am Zoom-Laptop: Zoom-Meeting öffnen. Die Diagnose klickt nichts an und speichert keine Namen oder Meeting-IDs.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)});
        var stages=new ComboBox{ItemsSource=ZoomProbe.Stages,SelectedIndex=0,Margin=new Thickness(0,0,0,8)};panel.Children.Add(stages);
        var start=new Button{Content="Aufnahme in 5 Sekunden",Padding=new Thickness(6),Margin=new Thickness(0,0,0,8)};panel.Children.Add(start);
        var status=new TextBlock{Text="Nach dem Start das passende Zoom-Menü manuell öffnen und offen lassen.",TextWrapping=TextWrapping.Wrap};panel.Children.Add(status);
        var open=new Button{Content="Lokalen Ergebnisordner öffnen",Margin=new Thickness(0,10,0,0),IsEnabled=false};panel.Children.Add(open); string? saved=null; bool closed=false; Closed+=(_,_)=>closed=true;
        open.Click+=(_,_)=>{if(saved!=null)try{Process.Start(new ProcessStartInfo(Path.GetDirectoryName(saved)!){UseShellExecute=true});}catch{}};
        start.Click+=async (_,_)=>{
            start.IsEnabled=false; int stage=stages.SelectedIndex; status.Text="Jetzt Zoom bedienen: Aufnahme beginnt in 5 Sekunden.";
            try {
                await Task.Delay(5000); if(closed)return;
                var task=ZoomProbe.Start(stage); if(await Task.WhenAny(task,Task.Delay(20000))!=task){status.Text="UIA antwortet nicht rechtzeitig. Keine Aktion ausgeführt; erneute Aufnahme erst nach Abschluss des Providers.";return;}
                var result=ZoomProbe.Save(await task); saved=result.Path; if(closed)return; open.IsEnabled=true;
                status.Text=result.Synced?"Lesende Aufnahme gespeichert und nach Google Drive kopiert.":"Lesende Aufnahme lokal gespeichert. Drive nicht eindeutig verfügbar; Ergebnisordner bei Bedarf manuell übertragen.";
            } catch { if(!closed)status.Text="Diagnose nicht möglich. Keine Zoom-Aktion ausgeführt."; }
            finally { if(!closed)start.IsEnabled=true; }
        };
    }
}
