using System.Collections.Generic;
using Jellyfin.Plugin.Comseg.Api;
using Jellyfin.Plugin.Comseg.Audio;
using Jellyfin.Plugin.Comseg.Comskip;
using Jellyfin.Plugin.Comseg.Configuration;
using Jellyfin.Plugin.Comseg.Edl;
using Jellyfin.Plugin.Comseg.Live;
using Jellyfin.Plugin.Comseg.Profiles;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Comseg.Tests;

/// <summary>Whether the rows stored for a recording are the audio decision's, as the status page says.</summary>
public class LiveJobStatusTests
{
    private const string Media = "/dvr/A/A 2026_12_08_20_00_00.ts";

    private static LiveJob Job(LiveCopy copy, bool publishAudio)
    {
        var settings = new RunSettings(
            new PluginConfiguration(),
            new ChannelProfile { Name = "Robin", Channels = "Robin*", PublishAudio = publishAudio },
            new RecordingRecord(Media, "Robin 1", null, "A", null, "timer"),
            new Dictionary<string, string>(),
            []);
        return new LiveJob(Media, "/tmp/comseg-test", new LiveBreakTracker(2, 20), copy, settings) { Audio = new AudioShadow([]) };
    }

    private static LiveCopy Copy() => new(new ScaledCopy(null!, NullLogger<ScaledCopy>.Instance), NullLogger.Instance, Media, Media + ".copy.ts", 0);

    [Fact]
    public void TheAudioRowsArePublishedUntilTheFinalPassStoresItsOwnResult()
    {
        using var copy = Copy();
        var job = Job(copy, publishAudio: true);
        Assert.True(job.AudioRowsPublished);

        // The final result is kept before it is stored; a store that waits or
        // fails leaves the audio rows in place, and the status says so.
        job.FinalBreaks = [new Break(120, 300)];
        Assert.True(job.AudioRowsPublished);

        job.FinalStored = true;
        Assert.False(job.AudioRowsPublished);
        Assert.True(job.PublishesAudio);
    }

    [Fact]
    public void AFinalPassThatKeptTheLiveRowsLeavesTheAudioRowsPublished()
    {
        using var copy = Copy();
        var job = Job(copy, publishAudio: true);
        job.FinalKeptLive = true;
        job.FinalBreaks = [new Break(120, 300)];
        job.FinalStored = true;
        Assert.True(job.AudioRowsPublished);
    }

    [Fact]
    public void AProfileInShadowNeverHasTheAudioRowsPublished()
    {
        using var copy = Copy();
        var job = Job(copy, publishAudio: false);
        Assert.False(job.AudioRowsPublished);
        job.FinalBreaks = [];
        job.FinalStored = true;
        Assert.False(job.AudioRowsPublished);
    }

    [Fact]
    public void TheStatusSaysWhichRowsClientsSeeAndWhenAFailedStoreLeavesThemUnknown()
    {
        var audio = new AudioShadow([]);
        Assert.EndsWith("; publishes no breaks", ComsegController.AudioStatus(audio, published: true, publishes: true, storeFailed: false), System.StringComparison.Ordinal);
        Assert.EndsWith("; publishes no breaks, but the last store failed, so Jellyfin may hold only some of them", ComsegController.AudioStatus(audio, published: true, publishes: true, storeFailed: true), System.StringComparison.Ordinal);
        Assert.EndsWith("; published no breaks while recording, until the final pass replaced them", ComsegController.AudioStatus(audio, published: false, publishes: true, storeFailed: false), System.StringComparison.Ordinal);
        Assert.EndsWith("; would publish no breaks", ComsegController.AudioStatus(audio, published: false, publishes: false, storeFailed: true), System.StringComparison.Ordinal);
    }
}
