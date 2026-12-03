using System;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The non-blocking take used by the provider chain: an exhausted bucket must
/// report "skip" at once instead of sleeping, so it cannot stall the providers
/// queued behind it.
/// </summary>
public class TokenBucketTests
{
    [Fact]
    public void EmptyBucket_TryTakeReturnsFalseImmediately()
    {
        var bucket = new TokenBucket(capacity: 1, TimeSpan.FromSeconds(4));

        Assert.True(bucket.TryTake());
        Assert.False(bucket.TryTake());
    }

    [Fact]
    public void TryTake_DrainsOnlyTheConfiguredBurst()
    {
        var bucket = new TokenBucket(capacity: 2, TimeSpan.FromMinutes(1));

        Assert.True(bucket.TryTake());
        Assert.True(bucket.TryTake());
        Assert.False(bucket.TryTake());
    }
}
