using System.Threading.Channels;

namespace TimeSloth.Services.Identity.Login;

/// <summary>
/// Hands a "forgot my password" request over to the background, so the answer is
/// given before anybody looks the account up.
/// </summary>
/// <remarks>
/// <para>
/// This is what makes the answer uniform in TIME as well as in content. An
/// existing account costs several calls to the identity provider and an unknown
/// one costs a single call; awaiting either would let a stopwatch tell them
/// apart, however identical the bodies are.
/// </para>
/// <para>
/// In memory and bounded. A request lost to a restart, or dropped because the
/// queue is full, costs the user a second click; an unbounded queue behind an
/// anonymous endpoint would cost the process its memory.
/// </para>
/// </remarks>
public sealed class PasswordResetQueue(TimeProvider clock)
{
    private const int Capacity = 200;

    /// <summary>How long one account waits between two mails.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);

    private readonly Channel<string> _requests =
        Channel.CreateBounded<string>(new BoundedChannelOptions(Capacity)
        {
            SingleReader = true,
            // TryWrite answers false when full; it never blocks the request.
            FullMode = BoundedChannelFullMode.Wait
        });

    private readonly Dictionary<string, DateTimeOffset> _lastSent = [];

    public bool TryEnqueue(string loginName) => _requests.Writer.TryWrite(loginName);

    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken ct) => _requests.Reader.ReadAllAsync(ct);

    /// <summary>
    /// Whether this account may be mailed now. The rate limiter counts a caller's
    /// requests; it cannot see that they all aim at one person's inbox.
    /// </summary>
    public bool TryClaimMail(string userId)
    {
        var now = clock.GetUtcNow();

        lock (_lastSent)
        {
            foreach (var stale in _lastSent.Where(e => now - e.Value >= Cooldown).Select(e => e.Key).ToList())
                _lastSent.Remove(stale);

            return _lastSent.TryAdd(userId, now);
        }
    }
}
