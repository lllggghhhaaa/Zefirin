using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

/// <summary>One segment file, with the counts that decide when compacting it is worthwhile.</summary>
internal sealed class Segment(Drive drive, int number, string path, SafeFileHandle handle)
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _readers; // With Retired added once no more are let in.
    private int _pending;
    private long _live;
    private long _deletions;
    private ulong _newestDeletion;
    private ulong _oldestDead = ulong.MaxValue;
    private DateTimeOffset? _deadSince;
    private long _erased;

    public Drive Drive => drive;

    public int Number => number;

    public string Path => path;

    public SafeFileHandle Handle => handle;

    /// <summary>Bytes written. Changed by the drive's writer only.</summary>
    public long Size;

    /// <summary>Compacting it failed because of damage. It stays as it is, so that nothing more is lost.</summary>
    public volatile bool Damaged;

    /// <summary>Its index was written, or can't be.</summary>
    public volatile bool Indexed;

    /// <summary>Held while records that are there already are changed.</summary>
    public Lock Changing { get; } = new();

    /// <summary>Part of the log in it can't be read; the other drives have what was there.</summary>
    public volatile bool HasGap;

    /* ---- Readers ---- */

    private const int Retired = int.MinValue;

    /// <summary>False once the segment is going away; its files have moved, so look them up again.</summary>
    public bool TryEnter()
    {
        if (Interlocked.Increment(ref _readers) > 0) return true;
        Exit();
        return false;
    }

    public void Exit()
    {
        if (Interlocked.Decrement(ref _readers) == Retired) _drained.TrySetResult();
    }

    /// <summary>Lets no more readers in and waits for the ones inside.</summary>
    public Task RetireAsync()
    {
        if ((Interlocked.Or(ref _readers, Retired) & ~Retired) == 0) _drained.TrySetResult();
        return _drained.Task;
    }

    /* ---- Records written but not yet in the index ---- */

    public bool HasPending => Volatile.Read(ref _pending) > 0;

    public void AddPending() => Interlocked.Increment(ref _pending);

    public void RemovePending() => Interlocked.Decrement(ref _pending);

    /* ---- Counts ---- */

    public void AddLive(long size)
    {
        lock (_lock) _live += size;
    }

    public void RemoveLive(long size, ulong sequence, DateTimeOffset time)
    {
        lock (_lock)
        {
            _live -= size;
            MarkDead(sequence, time);
        }
    }

    /// <summary>For a deletion that was live because it hid older versions, and now is one like any other.</summary>
    public void RetireDeletion(long size, ulong sequence)
    {
        lock (_lock)
        {
            _live -= size;
            AddDeletion(size, sequence);
        }
    }

    /// <summary>For a file record that something newer replaced.</summary>
    public void MarkDead(ulong sequence, DateTimeOffset time)
    {
        lock (_lock)
        {
            _oldestDead = Math.Min(_oldestDead, sequence);
            if (_deadSince is null || time < _deadSince) _deadSince = time;
        }
    }

    public void AddDeletion(long size, ulong sequence)
    {
        lock (_lock)
        {
            _deletions += size;
            _newestDeletion = Math.Max(_newestDeletion, sequence);
        }
    }

    /// <summary>Forgets that there are replaced files in here, before they are overwritten. Returns what MarkDead needs if that fails.</summary>
    public (ulong Oldest, DateTimeOffset? Since) TakeDead()
    {
        lock (_lock)
        {
            var dead = (_oldestDead, _deadSince);
            (_oldestDead, _deadSince) = (ulong.MaxValue, null);
            return dead;
        }
    }

    /// <summary>Counts records that were overwritten.</summary>
    /// <param name="deletions">How much of it were deletions.</param>
    public void AddErased(long size, long deletions = 0)
    {
        lock (_lock) (_erased, _deletions) = (_erased + size, _deletions - deletions);
    }

    /// <summary>Bytes of records that were overwritten.</summary>
    public long ErasedBytes
    {
        get
        {
            lock (_lock) return _erased;
        }
    }

    /// <summary>Sequence of the oldest replaced file record in here; MaxValue without one.</summary>
    public ulong OldestDead
    {
        get
        {
            lock (_lock) return _oldestDead;
        }
    }

    public DateTimeOffset? DeadSince
    {
        get
        {
            lock (_lock) return _deadSince;
        }
    }

    public long LiveBytes
    {
        get
        {
            lock (_lock) return _live + _deletions;
        }
    }

    /// <summary>Bytes compacting would free.</summary>
    /// <param name="oldestDeadElsewhere">Deletions older than this have nothing left to hide.</param>
    public long Garbage(ulong oldestDeadElsewhere)
    {
        lock (_lock) return Size - _live - (_newestDeletion < oldestDeadElsewhere ? 0 : _deletions);
    }
}
