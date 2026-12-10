using System;
using Microsoft.AspNetCore.SignalR.Client;

namespace GeneralUpdate.Core.Hubs;

public class RandomRetryPolicy : IRetryPolicy
{
    private readonly Random _random = new();

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        // If we've been reconnecting for less than 60 seconds so far, wait between
        // 1 and 10 seconds before the next reconnect attempt. The jitter floor
        // keeps a flapping server from being hammered with back-to-back reconnects.
        if (retryContext.ElapsedTime < TimeSpan.FromSeconds(60))
            return TimeSpan.FromSeconds(1 + _random.NextDouble() * 9);
        // If we've been reconnecting for more than 60 seconds so far, stop reconnecting.
        return null;
    }
}