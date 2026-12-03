using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;

namespace Leaf.Plugins.Pixoo.Tests;

/// <summary>
/// A <see cref="PortraitPackService"/> over in-memory stubs: entities, assets, a RedCompute that counts
/// every generation job it admits, a decoder and a manual clock. Nothing here reaches Leaf, RedCompute or a device.
/// </summary>
internal sealed class PortraitPackTestHost : IDisposable
{
    public FakeEntityStore Entities { get; } = new();
    public FakeAssets Assets { get; } = new();
    public ComputeStub Compute { get; } = new();
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
    public PortraitClipSettings Settings { get; } = new() { RetryCooldown = TimeSpan.Zero };
    public PortraitPackService Service { get; }
    public Guid AgentId { get; }
    public byte[] PortraitA { get; } = PortraitPipelineTests.SyntheticPortrait();
    public byte[] PortraitB { get; } = PortraitPipelineTests.SyntheticPortraitWithRaisedHandAndSkinColouredTop();
    public string AssetA { get; }
    public string AssetB { get; }

    public PortraitPackTestHost()
    {
        Entities.Add(FastPortraitWorkflowTests.Workflow(PortraitPackService.Workflow, FastPortraitWorkflowTests.BaseGraph()));
        Entities.Add(FastPortraitWorkflowTests.Workflow(PortraitPackService.QuietWorkflow, FastPortraitWorkflowTests.QuietGraph()));
        AssetA = Assets.Put(PortraitA, ".png");
        AssetB = Assets.Put(PortraitB, ".png");
        AgentId = Entities.Add("agent", "Ada", AgentData(AssetA)).Id;
        var reference = PortraitPackBuilder.DecodeAndBoxResize(new PortraitPackBuilder().Prepare(PortraitA).CropPng,
            Settings.Width, Settings.Height);
        Service = new PortraitPackService(Entities, Assets, new Tokens(), new HttpClient(Compute),
            new ReferenceDecoder(reference), Settings, Clock);
    }

    public static string Hash(byte[] portrait) => PortraitSourceFingerprint.Hash(portrait);

    public void UseAvatar(string assetId) => Entities.Replace(AgentId, AgentData(assetId));

    public PortraitPackStatus Status => Service.Status(AgentId);
    public PortraitClipStatus Clip(string key) => Status.Clips.Single(clip => clip.Key == key);
    public int PackEntities => Entities.OfType(PortraitPackService.PackEntityType).Count();

    /// <summary>Store a pack entity in exactly the shape the service writes, with every clip except <paramref name="missing"/>.</summary>
    public StoredPack SeedPack(byte[] portrait, string sourceAssetId, IEnumerable<string>? missing = null,
        byte[]? baseBytes = null, string? baseAssetId = null, byte fill = 90)
    {
        var prepared = new PortraitPackBuilder().Prepare(portrait);
        var baseId = baseAssetId ?? Assets.Put(baseBytes ?? PortraitPackBuilder.EncodePng(prepared.BasePixels), ".png");
        var skipped = (missing ?? []).ToHashSet();
        var loops = new Dictionary<string, string>();
        var clips = new JsonObject();
        foreach (var spec in PortraitClipPlan.Specs.Where(spec => !skipped.Contains(spec.Key)))
        {
            var loopId = Assets.Put(LoopJson(fill), ".json");
            loops[spec.Key] = loopId;
            clips[spec.Key] = new JsonObject
            {
                ["state"] = spec.State.ToString().ToLowerInvariant(),
                ["workflow"] = PortraitPackService.Workflow,
                ["seed"] = 7L,
                ["job_id"] = Guid.NewGuid().ToString(),
                ["video_asset"] = "stored-video",
                ["loop_asset"] = loopId,
                ["prompt"] = "stored prompt",
                ["negative"] = "stored negative",
                ["note"] = null,
                ["frozen_background_fraction"] = .5,
                ["generated_at"] = DateTimeOffset.UnixEpoch,
            };
        }
        var hash = Hash(portrait);
        var entity = Entities.Add(PortraitPackService.PackEntityType, $"Ada display pack {hash[..8]}", new JsonObject
        {
            ["owner_id"] = "system",
            ["agent_id"] = AgentId.ToString(),
            ["source_asset_id"] = sourceAssetId,
            ["source_hash"] = hash,
            ["pipeline_version"] = PortraitPackBuilder.PipelineVersion,
            ["generated_at"] = DateTimeOffset.UnixEpoch,
            ["crop_asset"] = Assets.Put(prepared.CropPng, ".png"),
            ["base_asset"] = baseId,
            ["source_square"] = new JsonObject(),
            ["clips"] = clips,
        });
        return new(entity.Id, baseId, loops, hash);
    }

    public static byte[] LoopJson(byte fill) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["schema"] = "leaf.pixoo.frame-loop/v1", ["width"] = 64, ["height"] = 64,
        ["frames"] = new JsonArray(new JsonObject
        {
            ["pixels"] = Convert.ToBase64String(Enumerable.Repeat(fill, RgbFrame.ByteCount).ToArray()),
            ["durationMs"] = 100,
        }),
    }.ToJsonString());

    private static JsonObject AgentData(string avatarAssetId)
        => new() { ["owner_id"] = "system", ["avatar"] = $"/api/assets/{avatarAssetId}" };

    public void Dispose() => Service.Dispose();

    public sealed record StoredPack(Guid EntityId, string BaseAssetId, IReadOnlyDictionary<string, string> LoopAssetIds,
        string Hash);

    private sealed class Tokens : IExecutionTokens
    {
        public PluginExecutionToken IssueSystem(PluginSystemExecutionTokenRequest request)
            => new("test-token", DateTimeOffset.UtcNow.AddMinutes(14), Guid.NewGuid().ToString());
    }

    /// <summary>Every "video" decodes to frames identical to the generation input, so processing always succeeds.</summary>
    private sealed class ReferenceDecoder(byte[] reference) : IVideoFrameDecoder
    {
        public Task<IReadOnlyList<DecodedVideoFrame>> DecodeAsync(byte[] video, int width, int height,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DecodedVideoFrame>>(Enumerable.Range(0, 5)
                .Select(_ => new DecodedVideoFrame(reference.ToArray(), width, height)).ToArray());
    }
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset now = start;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan by) => now += by;
}

internal sealed class FakeEntityStore : IEntityStore
{
    private readonly ConcurrentDictionary<Guid, LeafEntity> items = new();
    private int sequence;

    /// <summary>Entities the service created or replaced; seeding through <see cref="Add(string,string,JsonObject)"/> does not count.</summary>
    public int Creates;
    public int Replaces;

    public IEnumerable<LeafEntity> OfType(string type) => items.Values.Where(item => item.TypeSlug == type);

    public LeafEntity Add(LeafEntity entity) => items[entity.Id] = entity;

    public LeafEntity Add(string type, string name, JsonObject data)
    {
        var at = DateTimeOffset.UnixEpoch.AddMinutes(Interlocked.Increment(ref sequence));
        return Add(new LeafEntity(Guid.NewGuid(), type, $"{type}-{sequence}", name, RoundTrip(data), at, at, "test"));
    }

    public void Replace(Guid id, JsonObject data)
        => items[id] = items[id] with { Data = RoundTrip(data), UpdatedAt = items[id].UpdatedAt.AddSeconds(1) };

    public Task<LeafEntity?> GetAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(items.GetValueOrDefault(id));

    public Task<LeafEntity?> GetBySlugAsync(string typeSlug, string slug, CancellationToken ct = default)
        => Task.FromResult(items.Values.FirstOrDefault(item => item.TypeSlug == typeSlug && item.Slug == slug));

    public Task<LeafEntity?> GetBySlugAsync(string slug, CancellationToken ct = default)
        => Task.FromResult(items.Values.FirstOrDefault(item => item.Slug == slug));

    public Task<IReadOnlyList<LeafEntity>> QueryAsync(EntityQuery query, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<LeafEntity>>(items.Values
            .Where(item => item.TypeSlug == query.TypeSlug)
            .Where(item => query.DataEquals is null || query.DataEquals.All(pair =>
                item.Data[pair.Key] is JsonValue value && value.TryGetValue<string>(out var text)
                && text == pair.Value?.ToString()))
            .Take(query.Limit).ToArray());

    public Task<LeafEntity> CreateAsync(string typeSlug, string name, JsonObject? data = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Creates);
        return Task.FromResult(Add(typeSlug, name, data ?? new JsonObject()));
    }

    public Task<LeafEntity> ReplaceDataAsync(Guid id, JsonObject data, string? name = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Replaces);
        Replace(id, data);
        return Task.FromResult(items[id]);
    }

    public Task<LeafEntity> UpsertBySlugAsync(string typeSlug, string slug, string name, JsonObject? data = null,
        CancellationToken ct = default) => throw new NotSupportedException();

    public Task<LeafEntity> PatchAsync(Guid id, JsonObject dataPatch, string? name = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        items.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    // Stored entities come back as parsed JSON, as they do from PostgreSQL.
    private static JsonObject RoundTrip(JsonObject data) => JsonNode.Parse(data.ToJsonString())!.AsObject();
}

internal sealed class FakeAssets : IAssets
{
    public static readonly TimeSpan HomeRetryDelay = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, AssetFile> files = new();

    /// <summary>Asset ids whose home cannot be reached: reading them throws <see cref="AssetUnavailableException"/>.</summary>
    public ConcurrentDictionary<string, bool> Unreachable { get; } = new();

    /// <summary>A stable upload whose key matches is already stored somewhere unreachable.</summary>
    public Func<string, bool> UnreachableUpload { get; set; } = _ => false;

    /// <summary>Any other failure of a stable upload, by key.</summary>
    public Func<string, Exception?> UploadFault { get; set; } = _ => null;

    /// <summary>Any other failure of a read, by asset id.</summary>
    public Func<string, Exception?> ReadFault { get; set; } = _ => null;

    /// <summary>When set, every read waits for it first.</summary>
    public TaskCompletionSource? ReadGate { get; set; }

    public int Reads;

    public string Put(byte[] bytes, string extension)
    {
        var id = $"{Guid.NewGuid():N}{extension}";
        files[id] = new(bytes, ContentType(extension));
        return id;
    }

    public void Overwrite(string assetId, byte[] bytes) => files[assetId] = files[assetId] with { Bytes = bytes };

    public Task<AssetRef> UploadAsync(Stream content, string fileName, string? contentType = null, CancellationToken ct = default)
        => throw new NotSupportedException("The portrait pipeline only uses stable uploads.");

    public async Task<AssetRef> UploadIdempotentAsync(Stream content, string stableKey, string fileName,
        string? contentType = null, CancellationToken ct = default)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var id = $"stable-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableKey))).ToLowerInvariant()}{extension}";
        if (UploadFault(stableKey) is { } fault) throw fault;
        if (UnreachableUpload(stableKey) || Unreachable.ContainsKey(id)) throw new AssetUnavailableException(id, HomeRetryDelay);
        if (!files.ContainsKey(id))
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            files[id] = new(copy.ToArray(), contentType ?? ContentType(extension));
        }
        return new(id, GetUrl(id));
    }

    public string GetUrl(string assetId) => $"/api/assets/{assetId}";

    public async Task<AssetFile?> ReadAsync(string assetId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Reads);
        if (ReadGate is { } gate) await gate.Task;
        if (ReadFault(assetId) is { } fault) throw fault;
        if (Unreachable.ContainsKey(assetId)) throw new AssetUnavailableException(assetId, HomeRetryDelay);
        return files.GetValueOrDefault(assetId);
    }

    private static string ContentType(string extension) => extension switch
    {
        ".png" => "image/png",
        ".json" => "application/json",
        ".mp4" => "video/mp4",
        _ => "application/octet-stream",
    };
}

/// <summary>RedCompute: admits every generation request as a new job and counts it, whatever its idempotency key.</summary>
internal sealed class ComputeStub : HttpMessageHandler
{
    private readonly ConcurrentQueue<string> admissions = new();

    /// <summary>The X-Idempotency-Key of every admitted generation job, in order.</summary>
    public IReadOnlyList<string> Admissions => admissions.ToArray();
    public int Jobs => admissions.Count;

    /// <summary>The terminal status every job reports.</summary>
    public string Outcome { get; set; } = "Completed";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post)
        {
            admissions.Enqueue(request.Headers.TryGetValues("X-Idempotency-Key", out var keys) ? keys.Single() : "");
            return Json(new JsonObject { ["jobId"] = Guid.NewGuid().ToString() });
        }
        if (path.StartsWith("/jobs/", StringComparison.Ordinal) && path.EndsWith("/output", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 0, 0, 1]) });
        if (path.StartsWith("/jobs/", StringComparison.Ordinal))
            return Json(new JsonObject
            {
                ["terminal"] = true,
                ["status"] = Outcome,
                ["outputs"] = new JsonArray(new JsonObject { ["url"] = $"{path}/output", ["contentType"] = "video/mp4" }),
            });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Task<HttpResponseMessage> Json(JsonObject body)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        });
}
