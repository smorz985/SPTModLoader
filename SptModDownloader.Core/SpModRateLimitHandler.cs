using System.Net;

namespace SptModDownloader.Core;

/// <summary>
/// Keeps requests to sp-mod.com within the site's published rate limits
/// (https://sp-mod.com/docs/index.html#rate-limits: 40 requests / 10 s burst, 200 / 60 s sustained).
/// Requests are spaced out, and on HTTP 429 every sp-mod.com request waits for the
/// Retry-After period before the request is retried. Other hosts (GitHub etc.) pass straight through.
/// </summary>
public sealed class SpModRateLimitHandler : DelegatingHandler
{
    // 350 ms spacing = ~28 per 10 s and ~171 per 60 s, under both limits.
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);
    private const int MaxAttempts = 6;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly Action<TimeSpan>? _onRateLimited;
    private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;

    public SpModRateLimitHandler(HttpMessageHandler inner, Action<TimeSpan>? onRateLimited = null)
        : base(inner)
    {
        _onRateLimited = onRateLimited;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.Host.EndsWith("sp-mod.com", StringComparison.OrdinalIgnoreCase) != true)
        {
            return await base.SendAsync(request, ct).ConfigureAwait(false);
        }

        for (var attempt = 1; ; attempt++)
        {
            await WaitForTurnAsync(ct).ConfigureAwait(false);

            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= MaxAttempts)
            {
                return response;
            }

            var wait = GetRetryAfter(response) ?? DefaultRetryAfter;
            response.Dispose();
            Block(wait + TimeSpan.FromSeconds(1));
            _onRateLimited?.Invoke(wait);
        }
    }

    private async Task WaitForTurnAsync(CancellationToken ct)
    {
        // One caller at a time takes the next slot; a 429 seen meanwhile pushes the slot further out.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan delay;
                lock (_sync)
                {
                    var now = DateTimeOffset.UtcNow;
                    delay = _nextAllowed - now;
                    if (delay <= TimeSpan.Zero)
                    {
                        _nextAllowed = now + MinInterval;
                        return;
                    }
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Block(TimeSpan wait)
    {
        var until = DateTimeOffset.UtcNow + wait;
        lock (_sync)
        {
            if (until > _nextAllowed)
            {
                _nextAllowed = until;
            }
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            return delta;
        }

        if (retry?.Date is { } date)
        {
            var d = date - DateTimeOffset.UtcNow;
            return d > TimeSpan.Zero ? d : TimeSpan.Zero;
        }

        return null;
    }
}
