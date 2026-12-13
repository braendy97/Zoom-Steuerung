using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoom.Shared;

internal sealed class LanConfig
{
    public LanConfig() { }
    public string Address { get; set; } = "";
    public string Token { get; set; } = "";
    public string CertificateSha256 { get; set; } = "";
    public string? CertificatePath { get; set; }
    public string? CertificatePassword { get; set; }
    [JsonIgnore] public IPAddress Ip => IPAddress.Parse(Address);
    internal static string LocalPath(string path)
    {
        var root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zoom-Steuerung", "Security")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Sicherheitsdateien muessen lokal im Security-Ordner liegen.");
        return full;
    }
    internal static LanConfig Load(string path)
    {
        var local = LocalPath(path);
        if (new FileInfo(local).Length > 16384) throw new InvalidOperationException("Ungueltige Netzwerkkonfiguration.");
        var c = JsonSerializer.Deserialize<LanConfig>(File.ReadAllText(local), new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidOperationException("Netzwerkkonfiguration fehlt.");
        if (!IPAddress.TryParse(c.Address, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !Allowed(ip) || !Hex64(c.Token) || !Hex64(c.CertificateSha256)) throw new InvalidOperationException("Ungueltige Netzwerkkonfiguration.");
        return c;
    }
    internal static bool Allowed(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (ip.Equals(IPAddress.Loopback) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168));
    }
    internal static bool Hex64(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);
    internal bool Authorizes(string? header)
    {
        const string prefix = "Bearer ";
        if (header is null || !header.StartsWith(prefix, StringComparison.Ordinal) || !Hex64(header[prefix.Length..])) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Token), Convert.FromHexString(header[prefix.Length..]));
    }
    internal bool Matches(X509Certificate2? cert)
    {
        if (cert is null || DateTime.UtcNow < cert.NotBefore.ToUniversalTime() || DateTime.UtcNow > cert.NotAfter.ToUniversalTime()) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(CertificateSha256), cert.GetCertHash(HashAlgorithmName.SHA256));
    }
    internal X509Certificate2 LoadCertificate()
    {
        if (CertificatePath is null) throw new InvalidOperationException("Serverzertifikat fehlt.");
        var cert = X509CertificateLoader.LoadPkcs12FromFile(LocalPath(CertificatePath), CertificatePassword, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        if (!cert.HasPrivateKey || !Matches(cert)) { cert.Dispose(); throw new InvalidOperationException("Serverzertifikat ungueltig."); }
        return cert;
    }
    internal HttpClient CreateClient(int port)
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, cert, _, _) => Matches(cert) };
        var http = new HttpClient(handler) { BaseAddress = new UriBuilder("https", Ip.ToString(), port).Uri, Timeout = TimeSpan.FromSeconds(3) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return http;
    }
}
