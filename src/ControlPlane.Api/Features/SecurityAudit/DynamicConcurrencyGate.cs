namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// A resizable counting gate: at most <see cref="Limit"/> waiters may hold a slot
/// concurrently, and the limit can be raised/lowered AT RUNTIME (when the operator
/// changes SecurityAuditSettings.SbomMaxConcurrentCollections) without restarting
/// the API. Unlike <see cref="SemaphoreSlim"/> (immutable capacity), lowering the
/// limit never kills running slots — it simply stops admitting new ones until the
/// active count falls back under the new limit; raising it immediately releases
/// queued waiters.
///
/// Used by <see cref="SbomCollectionDispatcher"/> so fleet-wide SBOM collection
/// concurrency is configurable (default 4, minimum 1) while queued hosts always
/// pick up the latest setting. Cancellation-aware: a queued waiter unblocks when
/// its token is cancelled (e.g. operator cancel of a queued host).
///
/// Slot accounting invariant: _active counts every holder PLUS every waiter that
/// has been admitted (TrySetResult(true) succeeded). A hand-off transfers the
/// holder's slot without changing _active; a SetLimit admission increments it.
/// Cancelled waiters never consume a slot (TrySetResult on them fails and is
/// skipped), so no slot can leak through the cancel race.
/// </summary>
public sealed class DynamicConcurrencyGate
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
    private int _limit;
    private int _active;

    public DynamicConcurrencyGate(int initialLimit)
    {
        _limit = Math.Max(1, initialLimit);
    }

    /// <summary>Current effective concurrency limit (always >= 1).</summary>
    public int Limit
    {
        get { lock (_sync) return _limit; }
    }

    /// <summary>Number of slots currently in use (holders + admitted waiters).</summary>
    public int Active => Volatile.Read(ref _active);

    /// <summary>
    /// Raises or lowers the limit. Raising immediately admits as many queued
    /// waiters as the new headroom allows; lowering takes effect for future
    /// admissions (running holders are never aborted).
    /// </summary>
    public void SetLimit(int limit)
    {
        lock (_sync)
        {
            _limit = Math.Max(1, limit);
            DrainLocked();
        }
    }

    /// <summary>
    /// Waits for a slot (or cancellation). Returns an <see cref="IDisposable"/>
    /// that MUST be disposed to release the slot.
    /// </summary>
    public async Task<IDisposable> WaitAsync(CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool admittedNow;

        lock (_sync)
        {
            if (_active < _limit)
            {
                _active++;
                admittedNow = true;
            }
            else
            {
                _waiters.Enqueue(tcs);
                admittedNow = false;
            }
        }

        if (!admittedNow)
        {
            using (cancellationToken.Register(() => tcs.TrySetResult(false)))
            {
                var admitted = await tcs.Task.ConfigureAwait(false);
                if (!admitted)
                {
                    // Cancelled while queued: drop ourselves from the waiter queue
                    // so a later drain never hands us an (abandoned) slot. No slot
                    // was ever counted for us — nothing to release.
                    lock (_sync)
                    {
                        RemoveWaiterLocked(tcs);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }

        return new Slot(this);
    }

    private void Release()
    {
        lock (_sync)
        {
            // Hand this holder's slot to the next non-cancelled waiter ONLY while
            // there is headroom: after SetLimit LOWERED the capacity under load,
            // _active can still exceed the new _limit (running holders are never
            // aborted), and handing slots over unconditionally would defeat the
            // throttle-down. When there is no headroom, give the slot back and
            // let DrainLocked re-admit waiters as _active falls under the limit.
            while (_waiters.Count > 0 && _active < _limit)
            {
                var next = _waiters.Dequeue();
                if (next.TrySetResult(true))
                {
                    return;
                }

                // TrySetResult failed: the waiter was cancelled concurrently.
                // It never claimed a slot; try the next waiter.
            }

            // Nobody (admissible) waiting: give the slot back.
            _active = Math.Max(0, _active - 1);
            DrainLocked();
        }
    }

    private void RemoveWaiterLocked(TaskCompletionSource<bool> waiter)
    {
        // Queue<T> has no Remove(T): rebuild without the cancelled waiter.
        if (_waiters.Count == 0)
        {
            return;
        }

        var remaining = new List<TaskCompletionSource<bool>>(_waiters.Count);
        while (_waiters.Count > 0)
        {
            var candidate = _waiters.Dequeue();
            if (!ReferenceEquals(candidate, waiter))
            {
                remaining.Add(candidate);
            }
        }

        foreach (var candidate in remaining)
        {
            _waiters.Enqueue(candidate);
        }
    }

    private void DrainLocked()
    {
        while (_waiters.Count > 0 && _active < _limit)
        {
            var waiter = _waiters.Dequeue();
            if (waiter.TrySetResult(true))
            {
                // Admission from fresh headroom (SetLimit raise): count the slot.
                _active++;
            }

            // TrySetResult failed: cancelled waiter — skip without consuming headroom.
        }
    }

    private sealed class Slot : IDisposable
    {
        private DynamicConcurrencyGate? _gate;

        public Slot(DynamicConcurrencyGate gate) => _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}