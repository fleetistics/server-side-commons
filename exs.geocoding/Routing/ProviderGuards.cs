namespace exs.Geocoding;

/// <summary>
/// The breaker of one provider (spec 5.3): after <c>failures</c> failures in a row it is open for a pause and the provider is skipped; after the pause one trial call
/// goes through (half open): success closes it, failure opens it for another pause.
/// </summary>
internal sealed class ProviderBreaker
{
    private readonly int mFailures;
    private readonly TimeSpan mPause;
    private readonly TimeProvider mTime;
    private readonly object mLock = new();
    private int mCount;
    private DateTimeOffset? mOpenUntil;
    private bool mTrial;

    public ProviderBreaker(int failures, TimeSpan pause, TimeProvider time)
    {
        mFailures = Math.Max(1, failures);
        mPause = pause;
        mTime = time;
    }

    public bool IsOpen { get { lock (mLock) return mOpenUntil != null; } }

    /// <summary>May a call be made now?</summary>
    public bool TryEnter()
    {
        lock (mLock)
        {
            if (mOpenUntil == null) return true;
            if (mTime.GetUtcNow() < mOpenUntil) return false;
            if (mTrial) return false;      // the one trial call is out
            mTrial = true;
            return true;
        }
    }

    /// <returns>True when the breaker was open and this success closed it.</returns>
    public bool Success()
    {
        lock (mLock)
        {
            var wasOpen = mOpenUntil != null;
            mCount = 0; mOpenUntil = null; mTrial = false;
            return wasOpen;
        }
    }

    /// <returns>True when this failure opened the breaker, or opened it again after the trial call.</returns>
    public bool Failure()
    {
        lock (mLock)
        {
            if (mTrial)
            {
                mTrial = false;
                mOpenUntil = mTime.GetUtcNow() + mPause;
                return true;
            }
            if (++mCount < mFailures) return false;
            var opened = mOpenUntil == null;      // calls that were already out when it opened do not announce it again
            mOpenUntil = mTime.GetUtcNow() + mPause;
            return opened;
        }
    }

    /// <summary>The call was cut short by the caller or by the deadline, or the provider rejected the request: neither a success nor a failure of the provider.</summary>
    public void Abandon()
    {
        lock (mLock) mTrial = false;
    }
}

/// <summary>A token bucket: <c>rate</c> permits per second, a burst of one second's worth; a caller waits up to a limit for its permit.</summary>
internal sealed class TokenBucket
{
    private readonly double mRate;
    private readonly double mCapacity;
    private readonly TimeProvider mTime;
    private readonly object mLock = new();
    private double mTokens;
    private long mStamp;

    /// <param name="ratePerSecond">0 or less = no limit.</param>
    public TokenBucket(double ratePerSecond, TimeProvider time)
    {
        mRate = ratePerSecond;
        mCapacity = Math.Max(1, ratePerSecond);
        mTime = time;
        mTokens = mCapacity;
        mStamp = time.GetTimestamp();
    }

    /// <summary>True when a permit was taken, after waiting at most <paramref name="maxWait"/>; false when it would have to wait longer.</summary>
    public async Task<bool> TryAcquireAsync(TimeSpan maxWait, CancellationToken cancellationToken)
    {
        if (mRate <= 0) return true;
        TimeSpan wait;
        lock (mLock)
        {
            var now = mTime.GetTimestamp();
            mTokens = Math.Min(mCapacity, mTokens + mTime.GetElapsedTime(mStamp, now).TotalSeconds * mRate);
            mStamp = now;
            if (mTokens >= 1)
            {
                mTokens -= 1;
                return true;
            }
            wait = TimeSpan.FromSeconds((1 - mTokens) / mRate);
            if (wait > maxWait) return false;
            mTokens -= 1;      // the permit is reserved: later callers queue behind this one
        }
        await Task.Delay(wait, mTime, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
