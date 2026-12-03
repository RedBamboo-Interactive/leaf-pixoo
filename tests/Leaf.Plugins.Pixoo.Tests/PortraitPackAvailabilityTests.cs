using System.Text;

namespace Leaf.Plugins.Pixoo.Tests;

/// <summary>
/// A stored asset whose home computer cannot be reached is not a broken pack: the build stops without
/// spending a GPU job, the current pack stays, and the status says "unavailable" until a later build.
/// </summary>
public sealed class PortraitPackAvailabilityTests
{
    private static readonly string[] AllClips = PortraitClipPlan.Specs.Select(spec => spec.Key).ToArray();

    // a) A1: the stored pack's base cannot be read.
    [Fact]
    public async Task Unreachable_stored_base_launches_no_job_keeps_the_current_pack_and_is_adopted_once_readable()
    {
        using var host = new PortraitPackTestHost();
        var current = await ShowPortraitB(host);
        var stored = host.SeedPack(host.PortraitA, host.AssetA);
        host.Assets.Unreachable[stored.BaseAssetId] = true;
        host.UseAvatar(host.AssetA);

        await host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);

        AssertHeldBack(host, current, packEntities: 2);
        Assert.Contains(stored.BaseAssetId, host.Status.Error);

        await AssertRetriedAfterRetryAfter(host);
        var adopted = host.Service.Current(host.AgentId)!;
        Assert.Equal(stored.Hash, adopted.Provenance.SourceHash);
        Assert.Equal(AllClips.Order(), adopted.Clips.Keys.Order());
        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal(0, host.Entities.Creates);
        Assert.Equal(2, host.PackEntities);
        Assert.Equal("ready", host.Status.State);
        Assert.Null(host.Status.Error);
    }

    // b) A1: one clip loop of the stored pack cannot be read.
    [Fact]
    public async Task Unreachable_stored_clip_loop_launches_no_job_keeps_the_current_pack_and_is_adopted_once_readable()
    {
        using var host = new PortraitPackTestHost();
        var current = await ShowPortraitB(host);
        var stored = host.SeedPack(host.PortraitA, host.AssetA);
        host.Assets.Unreachable[stored.LoopAssetIds["listening"]] = true;
        host.UseAvatar(host.AssetA);

        await host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);

        AssertHeldBack(host, current, packEntities: 2);

        await AssertRetriedAfterRetryAfter(host);
        var adopted = host.Service.Current(host.AgentId)!;
        Assert.Equal(stored.Hash, adopted.Provenance.SourceHash);
        Assert.True(adopted.Clips.ContainsKey("listening"));
        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal(0, host.Entities.Creates);
        Assert.Equal("ready", host.Status.State);
    }

    // c) A2: the clip's stable upload in StoreClipAsync is unavailable on attempt 1.
    [Theory]
    [InlineData(":video")]
    [InlineData(":loop")]
    public async Task Unreachable_clip_upload_stops_after_its_one_job_without_a_second_attempt_or_another_clip(string upload)
    {
        using var host = new PortraitPackTestHost();
        host.SeedPack(host.PortraitA, host.AssetA, missing: ["resting-look-down", "dreaming"]);
        host.Assets.UnreachableUpload = key => key.EndsWith(upload, StringComparison.Ordinal);

        await host.Service.ScheduleAsync(host.AgentId);

        var kept = host.Service.Current(host.AgentId)!;
        Assert.Equal(1, host.Compute.Jobs);
        Assert.Contains(":resting-look-down:", host.Compute.Admissions[0]);
        Assert.Equal(AllClips.Length - 2, kept.Clips.Count);
        Assert.False(kept.Clips.ContainsKey("resting-look-down"));
        Assert.Equal(0, host.Entities.Creates);
        Assert.Equal(0, host.Entities.Replaces);
        Assert.Equal("unavailable", host.Status.State);
        Assert.Equal("unavailable", host.Clip("resting-look-down").Phase);
        Assert.Equal(1, host.Clip("resting-look-down").Attempts);
        Assert.Equal("pending", host.Clip("dreaming").Phase);

        // The retry is attempt 1 again: same seed, so the same RedCompute idempotency key.
        host.Assets.UnreachableUpload = _ => false;
        await AssertRetriedAfterRetryAfter(host);
        Assert.Equal(host.Compute.Admissions[0], host.Compute.Admissions[1]);
        Assert.Equal(3, host.Compute.Jobs);
        Assert.Equal(AllClips.Order(), host.Service.Current(host.AgentId)!.Clips.Keys.Order());
        Assert.Equal("ready", host.Status.State);
    }

    // d) The initial crop or base upload, or the generation input upload, is unavailable.
    [Theory]
    [InlineData(":crop:")]
    [InlineData(":base:")]
    public async Task Unreachable_initial_upload_launches_no_job_and_stores_no_pack(string upload)
    {
        using var host = new PortraitPackTestHost();
        var current = await ShowPortraitB(host);
        host.UseAvatar(host.AssetA);
        var hashA = PortraitPackTestHost.Hash(host.PortraitA);
        host.Assets.UnreachableUpload = key => key.Contains(upload, StringComparison.Ordinal) && key.EndsWith(hashA, StringComparison.Ordinal);

        await host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);

        AssertHeldBack(host, current, packEntities: 1);
    }

    [Fact]
    public async Task Unreachable_generation_input_upload_launches_no_job()
    {
        using var host = new PortraitPackTestHost();
        host.Assets.UnreachableUpload = key => key.Contains(":square:", StringComparison.Ordinal);

        await host.Service.ScheduleAsync(host.AgentId);

        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal("unavailable", host.Status.State);
        Assert.All(host.Status.Clips, clip => Assert.Equal("pending", clip.Phase));
    }

    [Fact]
    public async Task Unreachable_source_portrait_keeps_the_current_pack_and_recovers_to_ready()
    {
        using var host = new PortraitPackTestHost();
        var current = await ShowPortraitB(host);
        host.Assets.Unreachable[host.AssetB] = true;

        await host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);

        AssertHeldBack(host, current, packEntities: 1);
        Assert.Contains(host.AssetB, host.Status.Error);

        // Readable again and unchanged: the complete current pack is kept and the status is ready again.
        await AssertRetriedAfterRetryAfter(host);
        Assert.Same(current, host.Service.Current(host.AgentId));
        Assert.Equal("ready", host.Status.State);
    }

    // e) Genuinely malformed or missing stored packs behave as before: ignored, and a new pack is generated.
    public static TheoryData<string> MalformedPacks => new() { "bad-png", "bad-loop-json", "null-base", "no-base-field" };

    [Theory]
    [MemberData(nameof(MalformedPacks))]
    public async Task Malformed_stored_pack_is_still_ignored_and_regenerated(string defect)
    {
        using var host = new PortraitPackTestHost();
        host.Compute.Outcome = "Failed";
        var stored = defect switch
        {
            "bad-png" => host.SeedPack(host.PortraitA, host.AssetA, baseBytes: Encoding.UTF8.GetBytes("not a png")),
            "null-base" => host.SeedPack(host.PortraitA, host.AssetA, baseAssetId: "missing-base.png"),
            _ => host.SeedPack(host.PortraitA, host.AssetA),
        };
        if (defect == "bad-loop-json") host.Assets.Overwrite(stored.LoopAssetIds["speaking"], Encoding.UTF8.GetBytes("{ nope"));
        if (defect == "no-base-field")
        {
            var entity = (await host.Entities.GetAsync(stored.EntityId))!;
            var data = entity.Data.DeepClone().AsObject();
            data.Remove("base_asset");
            host.Entities.Replace(stored.EntityId, data);
        }

        await host.Service.ScheduleAsync(host.AgentId);

        Assert.Equal(1, host.Entities.Creates);
        Assert.Equal(AllClips.Length * host.Settings.MaximumAttemptsPerClip, host.Compute.Jobs);
        Assert.Equal("ready-partial", host.Status.State);
    }

    [Fact]
    public async Task Missing_clip_in_a_readable_stored_pack_is_still_generated()
    {
        using var host = new PortraitPackTestHost();
        var stored = host.SeedPack(host.PortraitA, host.AssetA, missing: ["speaking"]);

        await host.Service.ScheduleAsync(host.AgentId);

        Assert.Equal(1, host.Compute.Jobs);
        Assert.Contains(":speaking:", host.Compute.Admissions[0]);
        Assert.Equal(0, host.Entities.Creates);
        Assert.Equal(1, host.Entities.Replaces);
        Assert.NotNull((await host.Entities.GetAsync(stored.EntityId))!.Data["clips"]!["speaking"]);
        Assert.Equal(AllClips.Order(), host.Service.Current(host.AgentId)!.Clips.Keys.Order());
        Assert.Equal("ready", host.Status.State);
    }

    // f) Ordinary failures keep their attempts, cooldowns and states.
    [Fact]
    public async Task Ordinary_generation_failure_still_takes_two_attempts_ends_ready_partial_and_waits_the_failure_cooldown()
    {
        using var host = new PortraitPackTestHost();
        host.SeedPack(host.PortraitA, host.AssetA, missing: ["speaking"]);
        host.Compute.Outcome = "Failed";

        await host.Service.ScheduleAsync(host.AgentId);

        Assert.Equal(2, host.Compute.Jobs);
        Assert.NotEqual(host.Compute.Admissions[0], host.Compute.Admissions[1]);
        Assert.Equal("ready-partial", host.Status.State);
        Assert.Contains("speaking", host.Status.Error);
        Assert.Equal("failed", host.Clip("speaking").Phase);
        Assert.Equal(2, host.Clip("speaking").Attempts);

        var reads = host.Assets.Reads;
        host.Clock.Advance(FakeAssets.HomeRetryDelay + TimeSpan.FromSeconds(1));
        await host.Service.ScheduleAsync(host.AgentId);
        Assert.Equal(reads, host.Assets.Reads);
        host.Clock.Advance(host.Settings.AgentFailureCooldown);
        await host.Service.ScheduleAsync(host.AgentId);
        Assert.Equal(4, host.Compute.Jobs);
    }

    [Fact]
    public async Task Ordinary_upload_failure_still_fails_the_build_and_waits_the_failure_cooldown()
    {
        using var host = new PortraitPackTestHost();
        host.Assets.UploadFault = key => key.Contains(":crop:", StringComparison.Ordinal) ? new IOException("disk full") : null;

        await host.Service.ScheduleAsync(host.AgentId);

        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal("failed", host.Status.State);
        Assert.Equal("disk full", host.Status.Error);
        var reads = host.Assets.Reads;
        host.Clock.Advance(FakeAssets.HomeRetryDelay + TimeSpan.FromSeconds(1));
        await host.Service.ScheduleAsync(host.AgentId);
        Assert.Equal(reads, host.Assets.Reads);
    }

    // g) Cancellation propagates instead of being taken for a malformed pack or a failed attempt.
    [Fact]
    public async Task Cancellation_while_reading_the_stored_pack_propagates_and_generates_nothing()
    {
        using var host = new PortraitPackTestHost();
        var stored = host.SeedPack(host.PortraitA, host.AssetA);
        host.Assets.ReadFault = id => id == stored.BaseAssetId ? new OperationCanceledException() : null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Service.ScheduleAsync(host.AgentId));

        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal(0, host.Entities.Creates);
    }

    [Fact]
    public async Task Cancellation_while_storing_a_clip_propagates_without_a_second_attempt()
    {
        using var host = new PortraitPackTestHost();
        host.SeedPack(host.PortraitA, host.AssetA, missing: ["speaking", "dreaming"]);
        host.Assets.UploadFault = key => key.EndsWith(":video", StringComparison.Ordinal) ? new OperationCanceledException() : null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Service.ScheduleAsync(host.AgentId));

        Assert.Equal(1, host.Compute.Jobs);
    }

    [Fact]
    public async Task Cancelled_rebuild_request_throws()
    {
        using var host = new PortraitPackTestHost();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Service.RebuildAsync(host.AgentId, false, cancelled.Token));
    }

    [Fact]
    public async Task Builds_stay_single_flight_while_an_asset_is_unreachable()
    {
        using var host = new PortraitPackTestHost();
        var stored = host.SeedPack(host.PortraitA, host.AssetA);
        host.Assets.Unreachable[stored.BaseAssetId] = true;
        host.Assets.ReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);
        var second = host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);
        host.Assets.ReadGate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Same(first, second);
        Assert.Equal(2, host.Assets.Reads); // one source read and one base read, by one build
        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal("unavailable", host.Status.State);
    }

    /// <summary>Make portrait B's complete stored pack current; returns it.</summary>
    private static async Task<PortraitPack> ShowPortraitB(PortraitPackTestHost host)
    {
        host.SeedPack(host.PortraitB, host.AssetB, fill: 30);
        host.UseAvatar(host.AssetB);
        var pack = await host.Service.ScheduleAsync(host.AgentId, sourceChanged: true);
        Assert.NotNull(pack);
        Assert.Equal("ready", host.Status.State);
        Assert.Equal(0, host.Compute.Jobs);
        return pack;
    }

    private static void AssertHeldBack(PortraitPackTestHost host, PortraitPack current, int packEntities)
    {
        Assert.Equal(0, host.Compute.Jobs);
        Assert.Equal(0, host.Entities.Creates);
        Assert.Equal(0, host.Entities.Replaces);
        Assert.Equal(packEntities, host.PackEntities);
        Assert.Same(current, host.Service.Current(host.AgentId));
        var status = host.Status;
        Assert.Equal("unavailable", status.State);
        Assert.Contains("cannot be reached right now", status.Error);
        Assert.Contains("retr", status.Error, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Held back until the asset's RetryAfter (not the 10-minute failure cooldown), then the next ordinary
    /// Schedule builds again. Clears every unreachable asset before the retry.
    /// </summary>
    private static async Task AssertRetriedAfterRetryAfter(PortraitPackTestHost host)
    {
        var reads = host.Assets.Reads;
        await host.Service.ScheduleAsync(host.AgentId);
        Assert.Equal(reads, host.Assets.Reads);
        Assert.Equal("unavailable", host.Status.State);

        host.Assets.Unreachable.Clear();
        host.Clock.Advance(FakeAssets.HomeRetryDelay + TimeSpan.FromSeconds(1));
        await host.Service.ScheduleAsync(host.AgentId);
        Assert.True(host.Assets.Reads > reads);
    }
}
