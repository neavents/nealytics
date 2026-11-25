namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;
using System.Threading;
using Nealytics.Engine.Infrastructure.Configuration;

public sealed class TenantQueryGate
{
    private readonly int _maxPerProject;
    private readonly int _maxPerTenant;
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _projectActive = new(StringComparer.Ordinal);
    private readonly Dictionary<TenantGateKey, int> _tenantActive = new();

    public TenantQueryGate(TelemetryEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxConcurrentQueriesPerProject is < 1 or > 4_096)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:MaxConcurrentQueriesPerProject must be between 1 and 4096.");
        }
        if (options.MaxConcurrentQueriesPerTenant < 1
            || options.MaxConcurrentQueriesPerTenant > options.MaxConcurrentQueriesPerProject)
        {
            throw new InvalidOperationException(
                "TelemetryEngine:MaxConcurrentQueriesPerTenant must be between 1 and MaxConcurrentQueriesPerProject.");
        }
        _maxPerProject = options.MaxConcurrentQueriesPerProject;
        _maxPerTenant = options.MaxConcurrentQueriesPerTenant;
    }

    internal int ActiveProjectEntries
    {
        get
        {
            lock (_sync)
            {
                return _projectActive.Count;
            }
        }
    }

    internal int ActiveTenantEntries
    {
        get
        {
            lock (_sync)
            {
                return _tenantActive.Count;
            }
        }
    }

    public bool TryEnter(string projectKey, string? tenantKey, out Lease lease)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectKey);
        string? normalizedTenant = string.IsNullOrEmpty(tenantKey) ? null : tenantKey;
        lock (_sync)
        {
            int projectCount = _projectActive.GetValueOrDefault(projectKey);
            if (projectCount >= _maxPerProject)
            {
                lease = default;
                return false;
            }
            if (normalizedTenant is not null)
            {
                TenantGateKey key = new(projectKey, normalizedTenant);
                int tenantCount = _tenantActive.GetValueOrDefault(key);
                if (tenantCount >= _maxPerTenant)
                {
                    lease = default;
                    return false;
                }
                _tenantActive[key] = tenantCount + 1;
            }
            _projectActive[projectKey] = projectCount + 1;
            lease = new(this, projectKey, normalizedTenant);
            return true;
        }
    }

    private void Exit(string projectKey, string? tenantKey)
    {
        lock (_sync)
        {
            int projectNext = _projectActive[projectKey] - 1;
            if (projectNext <= 0)
            {
                _projectActive.Remove(projectKey);
            }
            else
            {
                _projectActive[projectKey] = projectNext;
            }
            if (tenantKey is not null)
            {
                TenantGateKey key = new(projectKey, tenantKey);
                int tenantNext = _tenantActive[key] - 1;
                if (tenantNext <= 0)
                {
                    _tenantActive.Remove(key);
                }
                else
                {
                    _tenantActive[key] = tenantNext;
                }
            }
        }
    }

    internal readonly struct TenantGateKey(string project, string tenant) : IEquatable<TenantGateKey>
    {
        public string Project { get; } = project;
        public string Tenant { get; } = tenant;

        public bool Equals(TenantGateKey other) =>
            string.Equals(Project, other.Project, StringComparison.Ordinal)
            && string.Equals(Tenant, other.Tenant, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is TenantGateKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                string.GetHashCode(Project, StringComparison.Ordinal),
                string.GetHashCode(Tenant, StringComparison.Ordinal));
    }

    public struct Lease : IDisposable
    {
        private TenantQueryGate? _gate;
        private readonly string? _projectKey;
        private readonly string? _tenantKey;

        internal Lease(TenantQueryGate gate, string projectKey, string? tenantKey)
        {
            _gate = gate;
            _projectKey = projectKey;
            _tenantKey = tenantKey;
        }

        public void Dispose()
        {
            TenantQueryGate? gate = Interlocked.Exchange(ref _gate, null);
            gate?.Exit(_projectKey!, _tenantKey);
        }
    }
}
