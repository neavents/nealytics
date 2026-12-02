namespace Nealytics.Engine.Features.KafkaIngestion;

using System;
using System.Threading;
using Confluent.Kafka;

public sealed record KafkaSourceHealthResponse(string Name, string State, string? Issue, DateTime ChangedAt);

internal sealed class KafkaSourceHealth
{
    private enum Phase
    {
        Starting = 0,
        Waiting = 1,
        Assigned = 2,
        Unavailable = 3,
        Failed = 4,
        Stopped = 5
    }

    private enum IssueSeverity
    {
        None = 0,
        Low = 1,
        Unavailable = 2,
        AssignmentLost = 3,
        Security = 4,
        Fatal = 5
    }

    private static readonly string[] PhaseNames =
    [
        "starting",
        "waiting",
        "assigned",
        "unavailable",
        "failed",
        "stopped"
    ];

    private readonly Lock _gate = new Lock();
    private readonly string _name;
    private readonly Func<DateTime> _now;
    private int _phase = (int)Phase.Starting;
    private string? _issue;
    private IssueSeverity _severity;
    private DateTime _changedAt;

    public KafkaSourceHealth() : this("default", () => DateTime.UtcNow)
    {
    }

    internal KafkaSourceHealth(Func<DateTime> now) : this("default", now)
    {
    }

    internal KafkaSourceHealth(string name, Func<DateTime> now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(now);
        _name = name;
        _now = now;
        _changedAt = now();
    }

    public KafkaSourceHealthResponse Snapshot()
    {
        lock (_gate)
        {
            return new KafkaSourceHealthResponse(_name, PhaseNames[_phase], _issue, _changedAt);
        }
    }

    public void Subscribed() => Change(Phase.Waiting, null, IssueSeverity.None);

    public void Assigned(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Phase next = count == 0 ? Phase.Waiting : Phase.Assigned;
        Change(next, null, IssueSeverity.None);
    }

    public void Revoked() => Change(Phase.Waiting, "rebalance", IssueSeverity.Low);

    public void Lost() => Change(Phase.Unavailable, "assignment_lost", IssueSeverity.AssignmentLost);

    public void NativeError(Error error)
    {
        if (!error.IsError)
        {
            return;
        }
        if (error.IsFatal)
        {
            Change(Phase.Failed, "fatal_error", IssueSeverity.Fatal);
        }
        else
        {
            (string issue, IssueSeverity severity) = ClassifyError(error.Code);
            Change(Phase.Unavailable, issue, severity);
        }
    }

    public void Confirmed()
    {
        if (Volatile.Read(ref _phase) != (int)Phase.Assigned)
        {
            Change(Phase.Assigned, null, IssueSeverity.None);
        }
    }

    public void Failed() => Change(Phase.Failed, "worker_failed", IssueSeverity.Fatal);

    public void Stopped() => Change(Phase.Stopped, null, IssueSeverity.None);

    private static (string Issue, IssueSeverity Severity) ClassifyError(ErrorCode code) => code switch
    {
        ErrorCode.Local_Ssl => ("tls_rejected", IssueSeverity.Security),
        ErrorCode.Local_Authentication or ErrorCode.SaslAuthenticationFailed
            or ErrorCode.UnsupportedSaslMechanism or ErrorCode.IllegalSaslState =>
            ("authentication_failed", IssueSeverity.Security),
        ErrorCode.TopicAuthorizationFailed or ErrorCode.GroupAuthorizationFailed
            or ErrorCode.ClusterAuthorizationFailed => ("authorization_failed", IssueSeverity.Security),
        ErrorCode.Local_AllBrokersDown or ErrorCode.Local_Transport or ErrorCode.BrokerNotAvailable
            or ErrorCode.NetworkException or ErrorCode.RequestTimedOut =>
            ("broker_unavailable", IssueSeverity.Unavailable),
        _ => ("broker_error", IssueSeverity.Low)
    };

    private void Change(Phase next, string? issue, IssueSeverity severity)
    {
        lock (_gate)
        {
            if (_phase >= (int)Phase.Failed)
            {
                return;
            }
            if (ShouldPreserveStrongerIssue(next, severity))
            {
                return;
            }
            if (_phase == (int)next && _issue == issue)
            {
                return;
            }
            _issue = issue;
            _severity = severity;
            _changedAt = _now();
            Volatile.Write(ref _phase, (int)next);
        }
    }

    private bool ShouldPreserveStrongerIssue(Phase next, IssueSeverity severity) =>
        _phase == (int)Phase.Unavailable
        && next is Phase.Waiting or Phase.Unavailable
        && severity < _severity;
}
