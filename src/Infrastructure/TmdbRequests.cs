using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Muqi.Infrastructure;

public sealed class TmdbAuthException(string message) : IOException(message);
public sealed class TmdbDeferredException(DateTimeOffset until) : IOException("TMDB 请求受限，已延期重试。")
{
    public DateTimeOffset Until { get; } = until;
}
public sealed class TmdbRequestException(string message, bool retryable = false, Exception? inner = null) : IOException(message, inner)
{
    public bool Retryable { get; } = retryable;
}

public sealed partial class TmdbClient
{
    private const int CacheCapacity = 200;
    private static readonly TimeSpan RequestSpacing = TimeSpan.FromMilliseconds(250);
    private readonly object requestLock = new();
    private readonly SemaphoreSlim startGate = new(1);
    private readonly SemaphoreSlim requestSlots = new(2);
    private readonly Dictionary<string, PendingRequest> pending = [];
    private readonly Dictionary<string, LinkedListNode<CachedResponse>> cache = [];
    private readonly LinkedList<CachedResponse> recency = [];
    private readonly TimeProvider time;
    private readonly Action<DateTimeOffset>? saveThrottle;
    private DateTimeOffset nextRequest, pausedUntil;
    private long responseRevision;

    public long BeginRefresh() { lock (requestLock) return responseRevision; }

    private sealed record CachedResponse(string Key, JsonElement Value, DateTimeOffset Expires, long Revision);

    private sealed class PendingRequest
    {
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<JsonElement> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters { get; set; }
        public bool Completed { get; set; }
    }

    private async Task<JsonElement> GetAsync(string path, string locale, CancellationToken ct, long refresh = -1)
    {
        ct.ThrowIfCancellationRequested();
        string key = path + (path.Contains('?') ? "&" : "?") + "language=" + locale;
        bool start = false;
        PendingRequest request;
        lock (requestLock)
        {
            if (cache.TryGetValue(key, out var node) && node.Value.Expires > time.GetUtcNow() && node.Value.Revision > refresh)
            {
                recency.Remove(node);
                recency.AddFirst(node);
                return node.Value.Value;
            }
            if (!pending.TryGetValue(key, out request!))
            {
                pending.Add(key, request = new());
                start = true;
            }
            request.Waiters++;
        }
        if (start) _ = CompleteRequestAsync(key, path, request);
        try { return await request.Result.Task.WaitAsync(ct); }
        finally
        {
            lock (requestLock)
            {
                if (--request.Waiters == 0)
                {
                    if (!request.Completed)
                    {
                        pending.Remove(key);
                        request.Stop.Cancel();
                    }
                    else request.Stop.Dispose();
                }
            }
        }
    }

    private async Task CompleteRequestAsync(string key, string path, PendingRequest request)
    {
        try
        {
            JsonElement value = await RequestAsync(key, request.Stop.Token);
            lock (requestLock)
            {
                request.Stop.Token.ThrowIfCancellationRequested();
                var now = time.GetUtcNow();
                foreach (var expired in cache.Values.Where(node => node.Value.Expires <= now).ToArray())
                {
                    recency.Remove(expired);
                    cache.Remove(expired.Value.Key);
                }
                if (cache.Remove(key, out var old)) recency.Remove(old);
                if (cache.Count >= CacheCapacity && recency.Last is { } leastRecent)
                {
                    cache.Remove(leastRecent.Value.Key);
                    recency.RemoveLast();
                }
                var days = value.ValueKind == JsonValueKind.Undefined ||
                    Child(value, "results") is { ValueKind: JsonValueKind.Array } results && results.GetArrayLength() == 0
                    ? 1 : path.StartsWith("search/", StringComparison.Ordinal) ? 7 : 30;
                cache[key] = recency.AddFirst(new CachedResponse(key, value, now.AddDays(days), ++responseRevision));
                // Publish and retire under the same lock so a forced caller never joins a completed request.
                FinishRequest(key, request);
                request.Result.TrySetResult(value);
            }
        }
        catch (Exception error)
        {
            lock (requestLock)
            {
                FinishRequest(key, request);
                if (request.Waiters == 0 || error is OperationCanceledException)
                    request.Result.TrySetCanceled();
                else request.Result.TrySetException(error);
            }
        }
    }

    private void FinishRequest(string key, PendingRequest request)
    {
        request.Completed = true;
        if (pending.TryGetValue(key, out var current) && current == request) pending.Remove(key);
        if (request.Waiters == 0) request.Stop.Dispose();
    }

    private async Task<JsonElement> RequestAsync(string key, CancellationToken ct)
    {
        string credential = ReadToken();
        var window = time.GetUtcNow() + TimeSpan.FromSeconds(30);
        int rateRetries = 0, transientRetries = 0;
        while (true)
        {
            DateTimeOffset? rateLimit = null;
            await requestSlots.WaitAsync(ct);
            try
            {
                var remaining = window - time.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                    throw new TmdbRequestException("TMDB 请求等待超时。", true);
                using var budget = new CancellationTokenSource(remaining, time);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
                using var message = new HttpRequestMessage(HttpMethod.Get, key);
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                using var response = await SendAsync(message, window, attempt.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var now = time.GetUtcNow();
                    var retry = response.Headers.RetryAfter;
                    var fallback = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, rateRetries + 1) + Random.Shared.NextDouble()));
                    var cooldown = retry?.Delta ?? fallback;
                    rateLimit = retry?.Date ?? (cooldown > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + cooldown);
                    if (rateLimit < now) rateLimit = now;
                    lock (requestLock)
                    {
                        if (rateLimit > pausedUntil) pausedUntil = rateLimit.Value;
                        rateLimit = pausedUntil;
                    }
                }
                else return await ReadAsync(response, key, attempt.Token);
            }
            catch (HttpRequestException error)
            {
                if (error.HttpRequestError is HttpRequestError.ProxyTunnelError or HttpRequestError.SecureConnectionError)
                    throw new TmdbRequestException(HttpTransport.Explain(error, " TMDB"), inner: error);
                if (++transientRetries > 3)
                    throw new TmdbRequestException(HttpTransport.Explain(error, " TMDB"), true, error);
            }
            catch (IOException error) when (error is not (TmdbAuthException or TmdbDeferredException or TmdbRequestException))
            {
                if (++transientRetries > 3)
                    throw new TmdbRequestException("TMDB 响应读取中断。", true, error);
            }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
            {
                if (++transientRetries > 3)
                    throw new TmdbRequestException("TMDB 请求超时。", true, error);
            }
            catch (TmdbRequestException error) when (error.Retryable && ++transientRetries <= 3) { }
            finally { requestSlots.Release(); }

            if (rateLimit is { } until)
            {
                if (rateRetries++ >= 5)
                {
                    var earliest = time.GetUtcNow() + TimeSpan.FromSeconds(2);
                    lock (requestLock)
                    {
                        if (pausedUntil < earliest) pausedUntil = earliest;
                        until = pausedUntil;
                    }
                    saveThrottle?.Invoke(until);
                    throw new TmdbDeferredException(until);
                }
                saveThrottle?.Invoke(until);
                if (until >= window) throw new TmdbDeferredException(until);
                continue;
            }
            var delay = TimeSpan.FromSeconds((transientRetries switch { 1 => 1, 2 => 3, _ => 10 }) +
                Random.Shared.NextDouble() * .2);
            if (time.GetUtcNow() + delay > window) throw new TmdbRequestException("TMDB 暂时不可用，请稍后重试。", true);
            await Task.Delay(delay, time, ct);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, DateTimeOffset window, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan pause;
            Task<HttpResponseMessage>? response = null;
            await startGate.WaitAsync(ct);
            try
            {
                DateTimeOffset until;
                lock (requestLock) until = pausedUntil;
                if (until >= window) throw new TmdbDeferredException(until);
                DateTimeOffset now = time.GetUtcNow();
                var start = until > nextRequest ? until : nextRequest;
                pause = start - now;
                if (pause <= TimeSpan.Zero)
                {
                    nextRequest = now + RequestSpacing;
                    response = http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                }
            }
            finally { startGate.Release(); }
            if (response != null) return await response;
            await Task.Delay(pause, time, ct);
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string key, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new TmdbAuthException("TMDB 已拒绝访问，请检查 Read Access Token。");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new TmdbRequestException($"无法获取 TMDB 资料（{(int)response.StatusCode}）。",
                (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var output = new MemoryStream();
        byte[] part = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(part, deadline.Token)) != 0)
        {
            if (output.Length + count > 4 * 1024 * 1024) throw new TmdbRequestException("TMDB 响应过大。");
            output.Write(part, 0, count);
        }
        using var document = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            key.StartsWith("search/", StringComparison.Ordinal) && Child(root, "results").ValueKind != JsonValueKind.Array)
            throw new TmdbRequestException("TMDB 返回了无法使用的资料。");
        return root.Clone();
    }
}
