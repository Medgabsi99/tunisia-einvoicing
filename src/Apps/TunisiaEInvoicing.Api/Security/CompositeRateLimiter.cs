namespace TunisiaEInvoicing.Api.Security;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;

/// <summary>
/// Combines a primary rate limiter (e.g. sliding window) and a secondary limiter (e.g. concurrency)
/// into a single composite rate limiter. Both limiters must grant a permit for the request to proceed.
/// </summary>
internal sealed class CompositeRateLimiter : RateLimiter
{
    private readonly RateLimiter _primary;
    private readonly RateLimiter _secondary;

    public CompositeRateLimiter(RateLimiter primary, RateLimiter secondary)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secondary = secondary ?? throw new ArgumentNullException(nameof(secondary));
    }

    public override TimeSpan? IdleDuration => _primary.IdleDuration;

    public override RateLimiterStatistics? GetStatistics() => _primary.GetStatistics();

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        var lease1 = _primary.AttemptAcquire(permitCount);
        if (!lease1.IsAcquired)
        {
            return lease1;
        }

        var lease2 = _secondary.AttemptAcquire(permitCount);
        if (!lease2.IsAcquired)
        {
            lease1.Dispose();
            return lease2;
        }

        return new CompositeLease(lease1, lease2);
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        var lease1 = await _primary.AcquireAsync(permitCount, cancellationToken).ConfigureAwait(false);
        if (!lease1.IsAcquired)
        {
            return lease1;
        }

        var lease2 = await _secondary.AcquireAsync(permitCount, cancellationToken).ConfigureAwait(false);
        if (!lease2.IsAcquired)
        {
            lease1.Dispose();
            return lease2;
        }

        return new CompositeLease(lease1, lease2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _primary.Dispose();
            _secondary.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _primary.DisposeAsync().ConfigureAwait(false);
        await _secondary.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    private sealed class CompositeLease : RateLimitLease
    {
        private readonly RateLimitLease _lease1;
        private readonly RateLimitLease _lease2;
        private int _disposed;

        public CompositeLease(RateLimitLease lease1, RateLimitLease lease2)
        {
            _lease1 = lease1;
            _lease2 = lease2;
        }

        public override bool IsAcquired => _lease1.IsAcquired && _lease2.IsAcquired;

        public override IEnumerable<string> MetadataNames
        {
            get
            {
                foreach (var name in _lease1.MetadataNames)
                {
                    yield return name;
                }
                foreach (var name in _lease2.MetadataNames)
                {
                    yield return name;
                }
            }
        }

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            return _lease1.TryGetMetadata(metadataName, out metadata) ||
                   _lease2.TryGetMetadata(metadataName, out metadata);
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                _lease2.Dispose();
                _lease1.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
