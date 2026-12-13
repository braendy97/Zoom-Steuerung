using System;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;

namespace Zoom.Shared;
internal sealed record PairRequest(string Nonce);
internal sealed record PairReply(string Token);
internal sealed class PairingGate(Func<string, CancellationToken, Task<bool>> confirm)
{
    readonly object gate = new();
    DateTimeOffset expires, nextAttempt;
    bool pending;
    internal bool IsOpen { get { lock (gate) return DateTimeOffset.UtcNow < expires; } }
    internal void Open() { lock (gate) { if (!pending) expires = DateTimeOffset.UtcNow.AddMinutes(2); } }
    internal static string Code(string fingerprint, string nonce)
    {
        if (!LanConfig.Hex64(fingerprint) || !LanConfig.Hex64(nonce)) throw new ArgumentException("Ungültiger Vergleichswert.");
        string h = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("ZS03B/PAIR/1:" + fingerprint.ToUpperInvariant() + ":" + nonce.ToUpperInvariant())));
        return h[..4] + "-" + h[4..8] + "-" + h[8..12];
    }
    internal async Task<bool> ApproveAsync(string fingerprint, string? nonce, CancellationToken cancelled)
    {
        if (!LanConfig.Hex64(nonce)) return false;
        lock (gate) {
            var now = DateTimeOffset.UtcNow;
            if (pending || now >= expires || now < nextAttempt || cancelled.IsCancellationRequested) return false;
            pending = true; nextAttempt = now.AddSeconds(15);
        }
        try {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var accepted = await confirm(Code(fingerprint, nonce!), timeout.Token).WaitAsync(timeout.Token);
            lock (gate) { if (!accepted || timeout.IsCancellationRequested || DateTimeOffset.UtcNow >= expires) return false; expires = default; return true; }
        } catch { return false; }
        finally { lock (gate) pending = false; }
    }
}
