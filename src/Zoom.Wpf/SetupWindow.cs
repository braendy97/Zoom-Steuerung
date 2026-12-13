using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Zoom.Shared;

namespace Zoom.Steuerung;

internal static class SetupStore
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zoom-Steuerung", "Security");
    internal static string Profile(string role) => Path.Combine(Root, $"{role}-profile.txt");
    internal static string? Existing(string role)
    {
        var p = Profile(role);
        if (!File.Exists(p)) return null;
        return LanConfig.LocalPath(File.ReadAllText(p).Trim());
    }
    internal static string[] LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(x => x.Address).Where(x => LanConfig.Allowed(x) && !IPAddress.IsLoopback(x))
        .Select(x => x.ToString()).Distinct().OrderBy(x => x).ToArray();
    internal static bool ValidRemote(string address) => IPAddress.TryParse(address, out var ip) && LanConfig.Allowed(ip) && !IPAddress.IsLoopback(ip) && ip.ToString() == address;
    static string PrivateDirectory()
    {
        Directory.CreateDirectory(Root);
        var dir = new DirectoryInfo(Path.Combine(Root, Guid.NewGuid().ToString("N")));
        var owner = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Windows-Benutzer fehlt.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.Create(dir, acl);
        return dir.FullName;
    }
    static string Save(string dir, string role, LanConfig config)
    {
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config));
        _ = LanConfig.Load(path);
        WriteAtomic(Profile(role), path);
        return path;
    }
    internal static string CreateServer(string address)
    {
        if (!ValidRemote(address) || !LocalAddresses().Contains(address)) throw new InvalidOperationException("Lokale private IPv4-Adresse erforderlich.");
        try { if (Existing("server") is string old) { var current = LanConfig.Load(old); if (current.Address == address) { using var valid = current.LoadCertificate(); return old; } } }
        catch { /* explicit setup may replace an invalid or expired local profile */ }
        var dir = PrivateDirectory();
        try
        {
            using var rsa = RSA.Create(3072);
            var req = new CertificateRequest("CN=Zoom-Steuerung", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Parse(address)); req.CertificateExtensions.Add(san.Build());
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string pfx = Path.Combine(dir, "server.pfx"); File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, password));
            var c = new LanConfig { Address = address, Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), CertificateSha256 = cert.GetCertHashString(HashAlgorithmName.SHA256), CertificatePath = pfx, CertificatePassword = password };
            using (var loaded = c.LoadCertificate()) { }
            return Save(dir, "server", c);
        }
        catch { try { Directory.Delete(dir, true); } catch { } throw; }
    }
    internal static string CreateClient(string address, string token, string fingerprint)
    {
        if (!ValidRemote(address) || !LanConfig.Hex64(token) || !LanConfig.Hex64(fingerprint)) throw new InvalidOperationException("Kopplungsdaten ungueltig.");

        var dir = PrivateDirectory();
        try { return Save(dir, "client", new LanConfig { Address = address, Token = token, CertificateSha256 = fingerprint }); }
        catch { try { Directory.Delete(dir, true); } catch { } throw; }
    }
    static void WriteAtomic(string path, string value)
    {
        var parent=Path.GetDirectoryName(path)!; Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllText(temp, value); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal static string? LastRole() => ReadRole(Path.Combine(Root,"startup.txt"));
    static string? ReadRole(string path) { if (!File.Exists(path)) return null; var role=File.ReadAllText(path).Trim(); return role is "server" or "client" ? role : null; }
    internal static void SaveRole(string role) { if (role is not ("server" or "client")) throw new ArgumentException(); WriteAtomic(Path.Combine(Root,"startup.txt"), role); }
    internal static async Task<string> PairClient(string address, Action<string> display, CancellationToken cancellation)
    {
        if (!ValidRemote(address)) throw new ArgumentException();
        var config=await ObtainPair(address,5187,display,cancellation);
        cancellation.ThrowIfCancellationRequested();
        return CreateClient(address,config.Token,config.CertificateSha256);
    }
    internal static async Task<LanConfig> ObtainPair(string address,int port,Action<string> display,CancellationToken cancellation)
    {
        if (!IPAddress.TryParse(address,out var ip) || !LanConfig.Allowed(ip)) throw new ArgumentException();
        string? fingerprint = null;
        var uri = new UriBuilder("https", address, port).Uri;
        using (var probe = new HttpClient(new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false,
            ServerCertificateCustomValidationCallback=(_,cert,_,_) => {
                if (cert is null || DateTime.UtcNow < cert.NotBefore.ToUniversalTime() || DateTime.UtcNow > cert.NotAfter.ToUniversalTime()) return false;
                fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256); return true;
            } }) { BaseAddress=uri, Timeout=TimeSpan.FromSeconds(5) })
        { using var hello = await probe.GetAsync("api/pair/hello", cancellation); if (hello.StatusCode != HttpStatusCode.NoContent || !LanConfig.Hex64(fingerprint)) throw new InvalidOperationException(); }
        var config = new LanConfig { Address=address, CertificateSha256=fingerprint!, Token=new string('0',64) };
        var nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        display(PairingGate.Code(fingerprint!, nonce));
        using var client = config.CreateClient(port); client.Timeout=TimeSpan.FromSeconds(75); client.DefaultRequestHeaders.Authorization=null;
        using var response = await client.PostAsJsonAsync("api/pair/request", new PairRequest(nonce), cancellation);
        response.EnsureSuccessStatusCode(); var reply=await response.Content.ReadFromJsonAsync<PairReply>(cancellationToken:cancellation);
        if (!LanConfig.Hex64(reply?.Token)) throw new InvalidOperationException();
        config.Token=reply!.Token;
        using var verify=config.CreateClient(port); var state=await verify.GetFromJsonAsync<Snapshot>("api/state",cancellation);
        if (state is not { Mode:"SIMULATION", Screen:2 }) throw new InvalidOperationException();
        cancellation.ThrowIfCancellationRequested();
        return config;
    }
    internal static void SelfTest()
    {
        void Check(bool ok) { if (!ok) throw new InvalidOperationException("Setup-Selbsttest fehlgeschlagen."); }
        Check(ValidRemote("192.168.1.10")); Check(ValidRemote("10.1.2.3")); Check(!ValidRemote("127.0.0.1"));
        Check(!ValidRemote("0.0.0.0")); Check(!ValidRemote("8.8.8.8")); Check(!ValidRemote("example.com"));
        Check(!ValidRemote("192.168.1.10:5187")); Check(LocalAddresses().All(ValidRemote));
        var dir=Path.Combine(Path.GetTempPath(),"ZS03B-role-"+Guid.NewGuid().ToString("N"));
        try { var file=Path.Combine(dir,"startup.txt"); Check(ReadRole(file) is null); WriteAtomic(file,"server"); Check(ReadRole(file)=="server"); WriteAtomic(file,"client"); Check(ReadRole(file)=="client"); WriteAtomic(file,"unknown"); Check(ReadRole(file) is null); }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
}

internal sealed record SetupSelection(string Role, string Path, bool NewServer);
internal sealed class SetupWindow : Window
{
    internal SetupSelection? Selection { get; private set; }
    readonly RadioButton server = new() { Content="Server – Zoom-Laptop", IsChecked=true, Margin=new Thickness(0,4,0,4) };
    readonly RadioButton client = new() { Content="Client – Bedien-PC", Margin=new Thickness(0,4,0,4) };
    readonly ComboBox addresses = new() { Margin=new Thickness(0,4,0,8) };
    readonly TextBox remote = new() { Margin=new Thickness(0,4,0,8) };
    readonly CheckBox repair = new() { Content="Erneut koppeln", Margin=new Thickness(0,4,0,8) };
    readonly TextBlock message = new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,8,0,0) };
    readonly TextBlock code = new() { FontSize=23, FontWeight=FontWeights.Bold, TextWrapping=TextWrapping.Wrap };
    readonly Button start = new() { Content="Starten", MinHeight=32, Margin=new Thickness(0,8,0,0) };
    readonly CancellationTokenSource cancellation = new();
    bool busy;
    internal SetupWindow()
    {
        Title="Zoom-Steuerung – Einrichtung"; Width=350; SizeToContent=SizeToContent.Height; WindowStartupLocation=WindowStartupLocation.CenterScreen; ResizeMode=ResizeMode.CanMinimize;
        var panel=new StackPanel { Margin=new Thickness(16) }; Content=panel;
        panel.Children.Add(new TextBlock { Text="SIMULATION · Bildschirm 2", FontWeight=FontWeights.Bold });
        panel.Children.Add(server); panel.Children.Add(client);
        var serverPanel=new StackPanel(); serverPanel.Children.Add(new TextBlock { Text="Lokale IP-Adresse" }); serverPanel.Children.Add(addresses); panel.Children.Add(serverPanel);
        var clientPanel=new StackPanel(); clientPanel.Children.Add(new TextBlock { Text="IP-Adresse des Servers" }); clientPanel.Children.Add(remote); clientPanel.Children.Add(repair); panel.Children.Add(clientPanel);
        addresses.ItemsSource=SetupStore.LocalAddresses(); if (addresses.Items.Count>0) addresses.SelectedIndex=0;
        try { if (SetupStore.Existing("server") is string s) addresses.SelectedItem=LanConfig.Load(s).Address; if (SetupStore.Existing("client") is string c) remote.Text=LanConfig.Load(c).Address; if (SetupStore.LastRole()=="client") client.IsChecked=true; } catch { }
        if (addresses.SelectedIndex<0 && addresses.Items.Count>0) addresses.SelectedIndex=0;
        void Update() { serverPanel.Visibility=server.IsChecked==true?Visibility.Visible:Visibility.Collapsed; clientPanel.Visibility=client.IsChecked==true?Visibility.Visible:Visibility.Collapsed; start.Content=server.IsChecked==true?"Server starten":"Verbinden"; }
        server.Checked+=(_,_)=>Update(); client.Checked+=(_,_)=>Update(); Update();
        panel.Children.Add(start); panel.Children.Add(message); panel.Children.Add(code);
        start.Click+=async (_,_)=>await Launch(); Closed+=(_,_)=>cancellation.Cancel();
    }
    async Task Launch()
    {
        if (busy) return; busy=true; start.IsEnabled=false; server.IsEnabled=false; client.IsEnabled=false; remote.IsEnabled=false; addresses.IsEnabled=false; repair.IsEnabled=false;
        try {
            if (server.IsChecked==true) {
                if (addresses.SelectedItem is not string ip) throw new InvalidOperationException();
                var old=SetupStore.Existing("server"); var path=SetupStore.CreateServer(ip);
                Selection=new("server",path,old!=path);
            } else {
                var ip=remote.Text.Trim(); if (!SetupStore.ValidRemote(ip)) throw new ArgumentException();
                var old=SetupStore.Existing("client");
                if (repair.IsChecked!=true && old is not null && LanConfig.Load(old).Address==ip) Selection=new("client",old,false);
                else { message.Text="Am Server gegebenenfalls Kopplung erlauben. Die Codes auf beiden PCs müssen übereinstimmen."; Selection=new("client",await SetupStore.PairClient(ip, value=>code.Text=value, cancellation.Token),false); }
            }
            if (!cancellation.IsCancellationRequested) DialogResult=true;
        } catch { if (!cancellation.IsCancellationRequested) { message.Text="Einrichtung nicht erfolgreich. IP, Server, Kopplung und Firewall prüfen."; code.Text=""; } }
        finally { busy=false; start.IsEnabled=true; server.IsEnabled=true; client.IsEnabled=true; remote.IsEnabled=true; addresses.IsEnabled=true; repair.IsEnabled=true; }
    }
}
