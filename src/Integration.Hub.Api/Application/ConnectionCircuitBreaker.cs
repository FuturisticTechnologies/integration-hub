// ---------------------------------------------------------------------------
// Per-connection circuit breaker for the dispatcher.
//
// After N consecutive transient failures the connection is paused for a
// cooldown, so one dead vendor stops consuming dispatcher time. When the
// cooldown elapses the next delivery acts as a probe: success closes the
// breaker, a failure re-opens it straight away.
//
// State is in memory (per instance). A restart simply starts with every breaker
// closed and the first failures re-trip it.
// ---------------------------------------------------------------------------
using Integration.Hub.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Integration.Hub.Api.Application;

public sealed class ConnectionCircuitBreaker(IOptions<ConnectorOptions> options)
{
    private readonly ConnectorOptions _options = options.Value;
    private readonly Dictionary<Guid, State> _states = [];
    private readonly object _gate = new();

    private sealed class State
    {
        public int Failures;
        public DateTimeOffset? OpenUntil;
    }

    private int Threshold => Math.Max(1, _options.CircuitBreakerFailureThreshold);
    private TimeSpan Cooldown => TimeSpan.FromSeconds(Math.Max(1, _options.CircuitBreakerCooldownSeconds));

    /// <summary>True while the connection is paused and must not be called.</summary>
    public bool IsOpen(Guid connectionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _states.TryGetValue(connectionId, out var s) && s.OpenUntil > now;
        }
    }

    /// <summary>Records a transient failure. Returns true when this failure paused the connection.</summary>
    public bool RecordFailure(Guid connectionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(connectionId, out var s))
            {
                _states[connectionId] = s = new State();
            }

            s.Failures++;
            if (s.Failures < Threshold)
            {
                return false;
            }

            s.OpenUntil = now + Cooldown;
            return true;
        }
    }

    public void RecordSuccess(Guid connectionId)
    {
        lock (_gate)
        {
            _states.Remove(connectionId);
        }
    }

    /// <summary>Connections currently paused. Feeds the paused-connections metric.</summary>
    public IReadOnlyList<Guid> Paused(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _states.Where(kv => kv.Value.OpenUntil > now).Select(kv => kv.Key).ToList();
        }
    }
}
