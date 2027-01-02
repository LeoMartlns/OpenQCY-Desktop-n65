namespace OpenQCY_Desktop.Linux.Services;

public sealed record ReconnectDecision(
    bool ShouldReconnect,
    TimeSpan[] Delays,
    bool PausedDueToInstability);

public sealed class LinuxReconnectPolicy
{
    public static readonly TimeSpan StableConnectionThreshold = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan InstabilityWindow = TimeSpan.FromMinutes(4);
    public static readonly TimeSpan SustainedStabilityClearThreshold = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan BackgroundRetryCooldown = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan[] IntentionalRestartDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(6),
    ];
    public static readonly TimeSpan[] UnexpectedDisconnectDelays =
    [
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(20),
    ];
    public const int MaxUnexpectedDropsBeforePause = 3;

    private readonly List<DateTimeOffset> _recentUnexpectedDrops = [];
    private DateTimeOffset? _connectedAt;
    private DateTimeOffset _lastDisconnectAt = DateTimeOffset.MinValue;
    private int _consecutiveUnstableDrops;

    public bool IsAutoReconnectPaused { get; private set; }
    public int ConsecutiveUnstableDrops => _consecutiveUnstableDrops;
    public int RecentDropCount => _recentUnexpectedDrops.Count;
    public DateTimeOffset LastDisconnectAt => _lastDisconnectAt;

    public void RecordConnected(DateTimeOffset now)
    {
        _connectedAt = now;
    }

    public ReconnectDecision RecordDisconnect(DateTimeOffset now, bool isIntentionalRestart)
    {
        _lastDisconnectAt = now;

        if (IsAutoReconnectPaused)
        {
            _connectedAt = null;
            return new ReconnectDecision(
                ShouldReconnect: false,
                Delays: [],
                PausedDueToInstability: true);
        }

        if (isIntentionalRestart)
        {
            _connectedAt = null;
            return new ReconnectDecision(
                ShouldReconnect: true,
                Delays: IntentionalRestartDelays,
                PausedDueToInstability: false);
        }

        if (_connectedAt.HasValue && now - _connectedAt.Value >= StableConnectionThreshold)
        {
            _consecutiveUnstableDrops = 0;
        }

        _connectedAt = null;
        return RecordUnexpectedDropInternal(now);
    }

    public ReconnectDecision RecordHandshakeFailure(DateTimeOffset now)
    {
        _lastDisconnectAt = now;
        _connectedAt = null;

        if (IsAutoReconnectPaused)
        {
            return new ReconnectDecision(
                ShouldReconnect: false,
                Delays: [],
                PausedDueToInstability: true);
        }

        return RecordUnexpectedDropInternal(now);
    }

    public ReconnectDecision RecordConnectFailure(DateTimeOffset now)
    {
        _lastDisconnectAt = now;
        _connectedAt = null;

        if (IsAutoReconnectPaused)
        {
            return new ReconnectDecision(
                ShouldReconnect: false,
                Delays: [],
                PausedDueToInstability: true);
        }

        return RecordUnexpectedDropInternal(now);
    }

    public bool RecordSustainedStabilityIfElapsed(DateTimeOffset now)
    {
        if (!_connectedAt.HasValue || now - _connectedAt.Value < SustainedStabilityClearThreshold)
        {
            return false;
        }

        IsAutoReconnectPaused = false;
        _consecutiveUnstableDrops = 0;
        _recentUnexpectedDrops.Clear();
        return true;
    }

    public void ResetForUserAction()
    {
        IsAutoReconnectPaused = false;
        _consecutiveUnstableDrops = 0;
        _recentUnexpectedDrops.Clear();
    }

    public bool CanRunBackgroundAutoReconnect(DateTimeOffset now) =>
        !IsAutoReconnectPaused && now - _lastDisconnectAt >= BackgroundRetryCooldown;

    private ReconnectDecision RecordUnexpectedDropInternal(DateTimeOffset now)
    {
        PruneOldDrops(now);
        _recentUnexpectedDrops.Add(now);
        _consecutiveUnstableDrops++;

        if (_consecutiveUnstableDrops >= MaxUnexpectedDropsBeforePause ||
            _recentUnexpectedDrops.Count >= MaxUnexpectedDropsBeforePause)
        {
            IsAutoReconnectPaused = true;
            return new ReconnectDecision(
                ShouldReconnect: false,
                Delays: [],
                PausedDueToInstability: true);
        }

        var delayIndex = Math.Min(_consecutiveUnstableDrops - 1, UnexpectedDisconnectDelays.Length - 1);
        return new ReconnectDecision(
            ShouldReconnect: true,
            Delays: [UnexpectedDisconnectDelays[delayIndex]],
            PausedDueToInstability: false);
    }

    private void PruneOldDrops(DateTimeOffset now)
    {
        var cutoff = now - InstabilityWindow;
        _recentUnexpectedDrops.RemoveAll(timestamp => timestamp < cutoff);
    }
}
