using System.Text;
using System.Text.Json;
using QuickTranslate.Models;
using QuickTranslate.Services;

const string Partial = "data: {\"choices\":[{\"delta\":{\"content\":\"half\"}}]}\n\n";
const string Done = "data: [DONE]\n\n";
const string JsonResult = """{"choices":[{"message":{"content":"complete"}}]}""";

var failures = 0;
await Check("Queued stream reuses ordinary translation", () => CheckQueue(firstStreaming: false));
await Check("Queued ordinary translation reuses stream", () => CheckQueue(firstStreaming: true));
await Check("Disabled cache still sends both requests", () => CheckQueue(firstStreaming: true, cache: false));
await Check("Unrelated cache hits bypass a busy model", async () =>
{
    using var fixture = new Fixture();
    fixture.Cache.Store(fixture.Settings, "cached", "local");
    fixture.Handler.Body = JsonResult;
    fixture.Handler.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = fixture.Translate(false);
    await fixture.Handler.Started.Task;
    var hit = await fixture.Service.TranslateAsync("cached", fixture.Settings, default);
    fixture.Handler.Hold.SetResult();
    Require(await first == "complete" && hit == "local" && fixture.Handler.Calls == 1, "Unexpected request");
});
await Check("Cache keys separate target languages, prompts and models", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = JsonResult;
    await fixture.Translate(true);
    fixture.Settings.TargetLanguage = "English";
    await fixture.Translate(false);
    fixture.Settings.TaskPrompt = TaskPrompts.Summary;
    await fixture.Translate(true);
    fixture.Settings.ModelId = "second";
    await fixture.Translate(false);
    Require(fixture.Handler.Calls == 4 && fixture.Cache.Count == 4, "Cache key collision");
});
await Check("Expired entries stay expired after restart", () =>
{
    using var fixture = new Fixture();
    var key = TranslationCacheService.BuildKey(fixture.Settings, "old")!;
    File.WriteAllText(fixture.CachePath, JsonSerializer.Serialize(new Dictionary<string, object>
    {
        [key] = new { Result = "stale", LastUsedAt = DateTimeOffset.UtcNow.AddDays(-31) }
    }));
    Require(!fixture.Cache.TryGet(fixture.Settings, "old", out _), "Expired entry returned");
    fixture.Cache.Store(fixture.Settings, "new", "fresh");
    var reloaded = new TranslationCacheService(fixture.CachePath);
    Require(reloaded.Count == 1 && reloaded.TryGet(fixture.Settings, "new", out var text) && text == "fresh",
        "Incorrect saved cache");
    return Task.CompletedTask;
});
await Check("Canceling after the first chunk allows a clean retry", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = Partial + Done;
    using var cancellation = new CancellationTokenSource();
    await using (var chunks = fixture.Service.StreamTranslateAsync("source", fixture.Settings, cancellation.Token)
                     .GetAsyncEnumerator())
    {
        Require(await chunks.MoveNextAsync(), "Missing first chunk");
        cancellation.Cancel();
        await ExpectFailure<OperationCanceledException>(() => chunks.MoveNextAsync().AsTask());
    }
    Require(fixture.History.Count == 0 && fixture.Cache.Count == 0, "Canceled translation saved");
    Require(await fixture.Translate(true) == "half" && fixture.Handler.Calls == 2, "Could not retry");
});
await Check("Canceled cache hit leaves history untouched", async () =>
{
    using var fixture = new Fixture();
    fixture.Cache.Store(fixture.Settings, "source", "cached");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await ExpectFailure<OperationCanceledException>(() => fixture.Translate(false, cancellation.Token));
    await ExpectFailure<OperationCanceledException>(() => fixture.Translate(true, cancellation.Token));
    Require(fixture.History.Count == 0 && fixture.Handler.Calls == 0, "Canceled request had side effects");
});
await Check("Cache hit does not rewrite history on the caller's UI context", async () =>
{
    using var fixture = new Fixture();
    fixture.Cache.Store(fixture.Settings, "source", "existing");
    var caller = new SynchronizationContext();
    var previous = SynchronizationContext.Current;
    var savedOffContext = false;
    fixture.History.Changed += (_, _) => savedOffContext = SynchronizationContext.Current != caller;
    Task<string> result;
    try
    {
        SynchronizationContext.SetSynchronizationContext(caller);
        result = fixture.Translate(false);
    }
    finally
    {
        SynchronizationContext.SetSynchronizationContext(previous);
    }
    Require(await result == "existing" && savedOffContext, "History wrote on the UI context");
});
await Check("Interrupted stream", () => CheckBroken(Partial));
await Check("Error after partial response", () => CheckBroken(Partial + "data: {\"error\":{\"message\":\"offline\"}}\n\n" + Done));
await Check("Malformed event", () => CheckBroken(Partial + "data: {broken}\n\n" + Done));
await Check("Provider output limit", () => CheckBroken(Partial + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" + Done));
await Check("Non-streaming content filter", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = """{"choices":[{"message":{"content":"half"},"finish_reason":"content_filter"}]}""";
    await ExpectFailure<InvalidOperationException>(() => fixture.Translate(false));
    Require(fixture.History.Count == 0 && fixture.Cache.Count == 0, "Filtered result saved");
});
await Check("Stream with local storage disabled", async () =>
{
    using var fixture = new Fixture();
    fixture.Settings.EnableTranslationCache = fixture.Settings.EnableTranslationHistory = false;
    fixture.Handler.Body = Partial + Done;
    Require(await fixture.Translate(true) == "half", "Lost text");
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    Require(!File.Exists(fixture.CachePath) && !File.Exists(fixture.HistoryPath), "Unexpected disk write");
});
await Check("Unsupported reasoning setting retries only once", async () =>
{
    using var fixture = new Fixture();
    fixture.Settings.ReasoningEffortByModel[fixture.Settings.ModelId] = "high";
    fixture.Handler.Body = Partial + Done;
    fixture.Handler.BadRequests = 1;
    Require(await fixture.Translate(true) == "half" && fixture.Handler.Calls == 2, "Missing fallback");
    fixture.Settings.EnableTranslationCache = false;
    fixture.Handler.BadRequests = 3;
    await ExpectFailure<InvalidOperationException>(() => fixture.Translate(true));
    Require(fixture.Handler.Calls == 4, "Too many retries");
});
await Check("SSE metadata, whitespace, finish and EOF", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = ": heartbeat\n\ndata: {\"choices\":[]}\n\n" + Partial +
        "data: {\"choices\":[{\"delta\":{\"content\":\" two\"},\"finish_reason\":\"stop\"}]}\n\n";
    Require(await fixture.Translate(true) == "half two", "Incorrect text");
    Require(await fixture.Translate(false) == "half two" && fixture.Handler.Calls == 1, "Cache miss");
});
await Check("JSON fallback for streaming calls", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = JsonResult;
    Require(await fixture.Translate(true) == "complete", "JSON fallback failed");
});
await Check("Blank chat response rejected", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = "data: {\"choices\":[{\"delta\":{\"content\":\"  \"}}]}\n\n" + Done;
    await ExpectFailure<InvalidOperationException>(() => Collect(
        fixture.Service.StreamChatAsync([new("user", "question")], fixture.Settings)));
});
await Check("Chat and image follow-ups preserve whitespace", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = Partial + "data: {\"choices\":[{\"delta\":{\"content\":\" \"}}]}\n\n" + Partial + Done;
    var service = fixture.Service;
    var settings = fixture.Settings;
    Require(await Collect(service.StreamChatAsync([new("user", "question")], settings)) == "half half", "Chat");
    Require(await Collect(service.StreamAskAsync("source", "result", "", "question", settings)) == "half half", "Ask");
    Require(await Collect(service.StreamAskAboutImageAsync([1], "result", "", "question", settings)) == "half half", "Image");
    Require(fixture.History.Count == 0 && fixture.Cache.Count == 0, "Follow-up saved as translation");
});
await Check("Quick questions keep the latest screenshot on its user turn across streaming and retry", async () =>
{
    using var fixture = new Fixture();
    var png = new byte[24577];
    new Random(42).NextBytes(png);
    var handler = fixture.Handler;
    fixture.Settings.ReasoningEffortByModel[fixture.Settings.ModelId] = "high";
    List<ChatMessage> messages =
    [
        new("user", "第一张", [1, 2]),
        new("assistant", "第一张的解释"),
        new("user", "这张有什么不同？", png)
    ];
    handler.InspectContent = async (content, token) =>
    {
        var bytes = await content.ReadAsByteArrayAsync(token);
        Require(bytes.LongLength == content.Headers.ContentLength, "Incorrect length");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var turns = root.GetProperty("messages");
        Require(turns.GetArrayLength() == messages.Count + 1, "Wrong number of turns");
        Require(turns[1].GetProperty("content").GetString() == "第一张", "Older image attached");
        Require(turns[2].GetProperty("role").GetString() == "assistant", "Changed role");
        var parts = turns[3].GetProperty("content");
        Require(parts[0].GetProperty("text").GetString() == messages[2].Content, "Changed uploaded question");
        Require(parts[1].GetProperty("image_url").GetProperty("url").GetString() ==
                "data:image/png;base64," + Convert.ToBase64String(png), "Wrong screenshot");
        if (messages.Count > 3)
            Require(turns[5].GetProperty("content").GetString() == "再解释一下", "Follow-up lost");
    };
    handler.Body = JsonResult;
    handler.BadRequests = 1;
    Require(await fixture.Service.ChatAsync(messages, fixture.Settings, default) == "complete", "Image request");
    messages.Add(new("assistant", "complete"));
    messages.Add(new("user", "再解释一下"));
    handler.Body = Partial + Done;
    handler.BadRequests = 1;
    Require(await Collect(fixture.Service.StreamChatAsync(messages, fixture.Settings)) == "half", "Stream");
    Require(handler.Calls == 4 && fixture.History.Count == 0 && fixture.Cache.Count == 0, "Retry or local storage");
});
await Check("Quick questions keep text-only messages as strings without image data", async () =>
{
    using var fixture = new Fixture();
    fixture.Handler.Body = JsonResult;
    fixture.Handler.InspectContent = async (content, token) =>
    {
        using var doc = JsonDocument.Parse(await content.ReadAsByteArrayAsync(token));
        var turns = doc.RootElement.GetProperty("messages");
        Require(turns[1].GetProperty("content").GetString() == "普通文本", "Text changed");
        Require(!turns.GetRawText().Contains("image_url"), "Unexpected screenshot");
    };
    await fixture.Service.ChatAsync([new("user", "普通文本")], fixture.Settings, default);
});
await Check("Saved history keeps favorites and omits derived display fields", () =>
{
    using var fixture = new Fixture();
    var entry = new TranslationHistoryEntry
    {
        SourceText = "source", ResultText = "**original**", ModelId = fixture.Settings.ModelId,
        IsFavorite = true
    };
    File.WriteAllText(fixture.HistoryPath, JsonSerializer.Serialize(new[] { entry }));
    fixture.History.Add(fixture.Settings, "source", "**updated**");
    var saved = new TranslationHistoryService(fixture.HistoryPath).GetEntries().Single();
    Require(saved.Id == entry.Id && saved.IsFavorite && saved.ResultPreview == "updated", "Lost favorite or preview");
    using var json = JsonDocument.Parse(File.ReadAllText(fixture.HistoryPath));
    Require(!json.RootElement[0].TryGetProperty("ResultPreview", out _), "Preview serialized into history");
    return Task.CompletedTask;
});
await Check("Screenshot bytes survive chunk boundaries, prompts and retry in all four modes", async () =>
{
    const string prompt = "中文 \"url\":\"data:image/png;base64,\"";
    foreach (var size in new[] { 1, 2, 24575, 24576, 24577, 49154 })
    {
        using var fixture = new Fixture();
        var png = new byte[size];
        new Random(size).NextBytes(png);
        var settings = fixture.Settings;
        settings.ReasoningEffortByModel[settings.ModelId] = "high";
        var handler = fixture.Handler;
        handler.Body = JsonResult;
        handler.InspectContent = async (content, token) =>
        {
            var length = content.Headers.ContentLength;
            using var output = new MemoryStream();
            await content.CopyToAsync(output, token);
            Require(length == output.Length && content.Headers.ContentType?.MediaType == "application/json", "Headers");
            using var doc = JsonDocument.Parse(output.ToArray());
            var root = doc.RootElement;
            Require(root.TryGetProperty("reasoning_effort", out _) == (handler.Calls % 2 == 1), "Retry arguments");
            var parts = root.GetProperty("messages")[1].GetProperty("content");
            var url = parts[1].GetProperty("image_url").GetProperty("url").GetString();
            Require(url == "data:image/png;base64," + Convert.ToBase64String(png), $"Image changed at {size} bytes");
            if (handler.Calls > 4)
                Require(parts[0].GetProperty("text").GetString()!.EndsWith(prompt), "Changed prompt");
        };
        var service = fixture.Service;
        handler.BadRequests = 1;
        await service.TranslateImageAsync(png, "screenshot", settings, default);
        handler.BadRequests = 1;
        await Collect(service.StreamTranslateImageAsync(png, "screenshot", settings));
        handler.BadRequests = 1;
        await service.AskAboutImageAsync(png, "", "", prompt, settings, default);
        handler.BadRequests = 1;
        await Collect(service.StreamAskAboutImageAsync(png, "", "", prompt, settings));
        Require(handler.Calls == 8 && fixture.History.Count == 1, "Retry count or duplicate history");
    }
});
await Check("Canceling a screenshot upload stops serialization without saving history", async () =>
{
    using var fixture = new Fixture();
    using var cancellation = new CancellationTokenSource();
    fixture.Handler.InspectContent = async (content, token) =>
    {
        using var output = new CancelAfterChunk(cancellation);
        await content.CopyToAsync(output, token);
        throw new Exception("Continued after cancellation");
    };
    await ExpectFailure<OperationCanceledException>(() =>
        fixture.Service.TranslateImageAsync(new byte[80000], "screenshot", fixture.Settings, cancellation.Token));
    Require(fixture.History.Count == 0, "Saved canceled image");
});
await Check("Idle cleanup reloads records and favorites, preserving changes and cache hits", () =>
{
    using var fixture = new Fixture();
    var settings = fixture.Settings;
    fixture.History.Add(settings, "source", "saved");
    var id = fixture.History.GetEntries().Single().Id;
    fixture.History.SetFavorite(id, true);
    fixture.Cache.Store(settings, "source", "saved");
    fixture.Cache.TryGet(settings, "source", out _);
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    Require(fixture.History.GetEntry(id) is { IsFavorite: true, ResultText: "saved" }, "Lost favorite");
    Require(fixture.Cache.TryGet(settings, "source", out var text) && text == "saved", "Lost cache");
    fixture.History.Delete(id);
    fixture.Cache.Clear();
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    Require(fixture.History.Count == 0 && fixture.Cache.Count == 0, "Restored deleted items");
    return Task.CompletedTask;
});
await Check("Idle cleanup stops retaining stale on-disk snapshots", () =>
{
    using var fixture = new Fixture();
    fixture.History.Add(fixture.Settings, "source", "original");
    fixture.Cache.Store(fixture.Settings, "source", "original");
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    new TranslationHistoryService(fixture.HistoryPath).Add(fixture.Settings, "source", "updated");
    new TranslationCacheService(fixture.CachePath).Store(fixture.Settings, "source", "updated");
    Require(fixture.History.GetEntries().Single().ResultText == "updated", "Stale history");
    Require(fixture.Cache.TryGet(fixture.Settings, "source", out var text) && text == "updated", "Stale cache");
    return Task.CompletedTask;
});
await Check("Idle cleanup retains unsaved data until disk writes succeed", () =>
{
    using var fixture = new Fixture();
    Directory.CreateDirectory(fixture.HistoryPath);
    Directory.CreateDirectory(fixture.CachePath);
    fixture.History.Add(fixture.Settings, "source", "saved");
    fixture.Cache.Store(fixture.Settings, "source", "saved");
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    Require(fixture.Cache.Count == 1 && fixture.History.Count == 1, "Discarded unsaved data");
    Directory.Delete(fixture.HistoryPath);
    Directory.Delete(fixture.CachePath);
    fixture.History.ReleaseMemory();
    fixture.Cache.ReleaseMemory();
    Require(new TranslationHistoryService(fixture.HistoryPath).Count == 1 &&
        new TranslationCacheService(fixture.CachePath).Count == 1, "Did not retry saves");
    return Task.CompletedTask;
});
return failures;

async Task Check(string name, Func<Task> test)
{
    try
    {
        await test().WaitAsync(TimeSpan.FromSeconds(10));
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL {name}: {ex.Message}");
        failures++;
    }
}

static async Task CheckQueue(bool firstStreaming, bool cache = true)
{
    using var fixture = new Fixture();
    fixture.Settings.EnableTranslationCache = cache;
    fixture.Handler.Body = firstStreaming && cache ? Partial.Replace("half", "complete") + Done : JsonResult;
    fixture.Handler.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = fixture.Translate(firstStreaming);
    await fixture.Handler.Started.Task;
    var second = fixture.Translate(!firstStreaming);
    fixture.Handler.Hold.SetResult();
    var results = await Task.WhenAll(first, second);
    Require(results.All(text => text == "complete"), "Wrong result");
    Require(fixture.Handler.Calls == (cache ? 1 : 2), $"Sent {fixture.Handler.Calls} HTTP requests");
    Require(fixture.History.Count == 1, "Duplicate history");
}

static async Task CheckBroken(string body)
{
    using var fixture = new Fixture();
    fixture.Handler.Body = body;
    await ExpectFailure<InvalidOperationException>(() => fixture.Translate(true));
    Require(fixture.Cache.Count == 0 && fixture.History.Count == 0, "Partial result persisted");
    fixture.Handler.Body = Partial + Done;
    Require(await fixture.Translate(true) == "half" && fixture.Handler.Calls == 2, "Retry failed");
}

static async Task ExpectFailure<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task<string> Collect(IAsyncEnumerable<string> stream)
{
    var result = new StringBuilder();
    await foreach (var chunk in stream) result.Append(chunk);
    return result.ToString();
}

sealed class Fixture : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("QuickTranslate-");
    private readonly HttpClient _client;
    public AppSettings Settings { get; } = new();
    public FakeHandler Handler { get; } = new();
    public string HistoryPath => Path.Combine(_directory.FullName, "history.json");
    public string CachePath => Path.Combine(_directory.FullName, "cache.json");
    public TranslationCacheService Cache { get; }
    public TranslationHistoryService History { get; }
    public MagpieTranslationService Service { get; }

    public Fixture()
    {
        _client = new HttpClient(Handler);
        Cache = new(CachePath);
        History = new(HistoryPath);
        Service = new(Cache, History, _client);
    }

    public async Task<string> Translate(bool stream, CancellationToken token = default)
    {
        if (!stream) return await Service.TranslateAsync("source", Settings, token);
        var result = new StringBuilder();
        await foreach (var chunk in Service.StreamTranslateAsync("source", Settings, token)) result.Append(chunk);
        return result.ToString();
    }

    public void Dispose()
    {
        _client.Dispose();
        _directory.Delete(recursive: true);
    }
}

sealed class FakeHandler : HttpMessageHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? Hold { get; set; }
    public int Calls { get; private set; }
    public int BadRequests { get; set; }
    public string Body { get; set; } = "";
    public Func<HttpContent, CancellationToken, Task>? InspectContent { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        if (InspectContent != null) await InspectContent(request.Content!, token);
        Started.TrySetResult();
        if (Hold != null) await Hold.Task.WaitAsync(token);
        if (BadRequests > 0)
        {
            BadRequests--;
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
        }
        return new HttpResponseMessage
        {
            Content = new StringContent(Body, Encoding.UTF8, Body.StartsWith('{') ? "application/json" : "text/event-stream")
        };
    }
}

sealed class CancelAfterChunk(CancellationTokenSource cancellation) : MemoryStream
{
    private int _writes;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        var result = base.WriteAsync(buffer, token);
        if (++_writes == 2) cancellation.Cancel();
        return result;
    }
}
