using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Comseg.Audio;
using Jellyfin.Plugin.Comseg.Edl;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Comseg.Tests;

public class AudioDecisionTests
{
    private static readonly Break[] StoredBreaks = [new(1000, 1200)];

    private static AudioEvidence Evidence(IEnumerable<AudioSpan> spans, IEnumerable<AudioEdge>? edges = null)
    {
        var evidence = new AudioEvidence();
        evidence.Add(spans, edges ?? []);
        return evidence;
    }

    private static AudioSpan Advert(double start, double end) => new(start, end, AudioKind.Advert);

    [Fact]
    public void WhereAMatchFellInTheStoredRecordingSaysWhatItIs()
    {
        // Inside a stored break, 3 s after its start: an advert, and the break started 3 s before it.
        var (span, edges) = AudioLabels.Label(500, 1003, 10, StoredBreaks);
        Assert.Equal(Advert(500, 510), span);
        Assert.Equal([new AudioEdge(497, true)], edges);

        // Across the stored break's start: the edge sits at the same place in the match.
        (span, edges) = AudioLabels.Label(500, 995, 20, StoredBreaks);
        Assert.Null(span);
        Assert.Equal([new AudioEdge(505, true)], edges);

        // Ending just before the stored break's end: an advert, and the break ends 4 s after it.
        (span, edges) = AudioLabels.Label(800, 1176, 20, StoredBreaks);
        Assert.Equal(Advert(800, 820), span);
        Assert.Equal([new AudioEdge(824, false)], edges);

        // Outside: programme audio.
        (span, edges) = AudioLabels.Label(100, 300, 30, StoredBreaks);
        Assert.Equal(new AudioSpan(100, 130, AudioKind.Programme), span);
        Assert.Empty(edges);
    }

    [Fact]
    public void AudioHeardAsBothIsTrustedAsNeither()
    {
        var evidence = Evidence([Advert(100, 130), Advert(125, 160), new AudioSpan(140, 150, AudioKind.Programme)]);
        Assert.Equal([Advert(100, 140), Advert(150, 160)], evidence.Adverts);
        Assert.Empty(evidence.Programme);
    }

    [Fact]
    public void OneAdvertAloneOpensNoBreakButTwoOrAnEdgeFirstDo()
    {
        Assert.Empty(ShadowDecision.Decide(null, null, Evidence([Advert(100, 130)]), 20));

        var two = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(170, 200)]), 20);
        Assert.Equal([new DecidedRow(new Break(100, 200), RowSource.Audio)], two);

        var edged = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130)], [new AudioEdge(92, true), new AudioEdge(140, false)]), 20);
        Assert.Equal([new DecidedRow(new Break(92, 140), RowSource.Audio)], edged);
    }

    [Fact]
    public void AGrowingComskipEndReachesOnlyAsFarAsIsConfirmed()
    {
        // The end moved on by a minute since the analysis before: it is the file's end, not the break's.
        var previous = new[] { new Break(1000, 1060) };
        var latest = new[] { new Break(1000, 1120) };
        var rows = ShadowDecision.Decide(latest, previous, new AudioEvidence(), 20);
        Assert.Equal([new DecidedRow(new Break(1000, 1060), RowSource.Comskip)], rows);

        // Adverts heard later in it carry the end that far, still short of the file's end.
        rows = ShadowDecision.Decide(latest, previous, Evidence([Advert(1070, 1100)]), 20);
        Assert.Equal(new Break(1000, 1100), rows.Single().Break);

        // A settled end stands, and an implied edge near it replaces it.
        rows = ShadowDecision.Decide(latest, latest, Evidence([], [new AudioEdge(1112, false)]), 20);
        Assert.Equal(new Break(1000, 1112), rows.Single().Break);
    }

    [Fact]
    public void WhenTheChannelsAudioIsTrustedComskipAloneWaitsForTheFinalPass()
    {
        var latest = new[] { new Break(500, 600), new Break(1000, 1200) };
        var audio = Evidence([Advert(1010, 1040), Advert(1060, 1150)], [new AudioEdge(1000, true)]);
        var rows = ShadowDecision.Decide(latest, latest, audio, 20, trustAudio: true);

        // 500-600 has no audio evidence and is held back; 1000-1200 keeps the audio's start and takes Comskip's end, 50 s on.
        Assert.Equal([new DecidedRow(new Break(1000, 1200), RowSource.Audio | RowSource.Comskip)], rows);

        // An end the audio implies is not moved by Comskip.
        audio = Evidence([Advert(1010, 1040), Advert(1060, 1150)], [new AudioEdge(1000, true), new AudioEdge(1155, false)]);
        Assert.Equal(new Break(1000, 1155), ShadowDecision.Decide(latest, latest, audio, 20, trustAudio: true).Single().Break);
    }

    [Fact]
    public void ProgrammeAudioCutsARow()
    {
        var latest = new[] { new Break(1000, 1300) };
        var rows = ShadowDecision.Decide(latest, latest, Evidence([new AudioSpan(1180, 1200, AudioKind.Programme)]), 20);
        Assert.Equal([new Break(1000, 1180), new Break(1200, 1300)], rows.Select(r => r.Break));
    }

    [Fact]
    public void TheListenerHearsAStoredAdvertAsTheRecordingGrows()
    {
        // A stored recording whose break, 1000-1200 s, holds an advert from 1010 s.
        var storedItems = AudioMatchTests.Noise(Fingerprint.ItemAt(1500), 1);
        var stored = new StoredRecording(new StoredRecordingInfo("/s.ts", "Robin 1", null, DateTime.UtcNow, 1500, StoredBreaks), storedItems);

        // The recording airs that advert, 30 s of it, from 400 s.
        var live = AudioMatchTests.Noise(Fingerprint.ItemAt(900), 2);
        AudioMatchTests.Blur(storedItems.AsSpan(Fingerprint.ItemAt(1010), Fingerprint.ItemAt(30)), 2, 3).CopyTo(live, Fingerprint.ItemAt(400));

        var listener = new AudioListener([stored]);
        var heard = 0;
        foreach (var t in new[] { 300.0, 415, 430, 600 })
        {
            var to = Fingerprint.ItemAt(t);
            listener.Hear(heard, live.AsSpan(heard, to - heard));
            heard = to;
            listener.Search([]);
        }

        var advert = Assert.Single(listener.Evidence.Adverts);
        Assert.InRange(advert.Start, 399, 401);
        Assert.InRange(advert.End, 429, 431);
        // 10 s into the stored break: the recording's break started 10 s before it.
        Assert.Contains(listener.Evidence.Edges, e => e.IsStart && Math.Abs(e.At - 390) < 1.5);
    }

    [Fact]
    public void OneAdvertMatchSplitByProgrammeAudioIsStillOneMatch()
    {
        var evidence = Evidence([Advert(100, 160), new AudioSpan(125, 135, AudioKind.Programme)]);
        Assert.Equal(2, evidence.Adverts.Count);
        Assert.Equal(1, evidence.AdvertMatchesIn(100, 160));
        Assert.Empty(ShadowDecision.Decide(null, null, evidence, 20));
    }

    [Fact]
    public void ABreakNewInThisAnalysisKeepsItsEnd()
    {
        // Nothing in the analysis before matches it: it is not a growing one.
        var rows = ShadowDecision.Decide([new Break(1000, 1120)], [new Break(400, 500)], new AudioEvidence(), 20);
        Assert.Equal(new Break(1000, 1120), rows.Single().Break);
        rows = ShadowDecision.Decide([new Break(1000, 1120)], [], new AudioEvidence(), 20);
        Assert.Equal(new Break(1000, 1120), rows.Single().Break);
    }

    [Fact]
    public void ChannelsKeepApartAndOldAudioIsNotUsed()
    {
        Assert.NotEqual(AudioStore.Key("频道一"), AudioStore.Key("频道二"));
        Assert.Equal(AudioStore.Key("Télé One"), AudioStore.Key(" Télé One "));
        Assert.StartsWith("tele-one-", AudioStore.Key("Télé One"), StringComparison.Ordinal);

        var root = Path.Combine(Path.GetTempPath(), "comseg-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new AudioStore(new FakePaths(root), NullLogger<AudioStore>.Instance);
            var items = AudioMatchTests.Noise(100, 1);
            store.Add(new StoredRecordingInfo("/a.ts", "Robin 1", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, 12, []), items);
            store.Add(new StoredRecordingInfo("/b.ts", "Robin 1", DateTime.UtcNow.AddDays(-2), DateTime.UtcNow, 12, []), items);
            Assert.Equal(2, store.Count("Robin 1"));

            // b ages past 45 days with nothing new stored to prune it: it is not loaded.
            var bJson = Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).Contains("/b.ts", StringComparison.Ordinal));
            File.WriteAllText(bJson, File.ReadAllText(bJson).Replace(DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), DateTime.UtcNow.AddDays(-50).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
            Assert.Equal(["/a.ts"], store.Load("Robin 1").Select(r => r.Info.Path));
            Assert.Equal(1, store.Count("Robin 1"));
            Assert.Empty(store.Load("Robin 4"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TheComskipStatusSaysWhetherTheLogoWasUsed()
    {
        var status = Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("frames=150010\nseconds=3000.16\nlogo=disabled\nlogo_fraction=0.1854\nthreshold=1.050\nbreak=0.00 52.24 26.571\nbreak=1092.46 1375.76 18.720\n");
        Assert.NotNull(status);
        Assert.True(status!.WithoutLogo);
        Assert.Equal(3000.16, status.Seconds, 2);
        Assert.Equal((new Break(1092.46, 1375.76), 18.72), status.Breaks[1]);
        Assert.False(Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("logo=found\n")!.WithoutLogo);
        Assert.Null(Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("frames=1\n"));
    }

    [Fact]
    public void AnAnalysisWithoutTheLogoWaitsWhereTheChannelHasAudioHistory()
    {
        var stored = new StoredRecording(new StoredRecordingInfo("/s.ts", "Robin 1", null, DateTime.UtcNow, 10, StoredBreaks), AudioMatchTests.Noise(100, 1));
        var shadow = new AudioShadow([stored]);
        Assert.False(shadow.HoldsBackComskip);
        shadow.Analysed([new Break(500, 600)], Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("logo=none\n"));
        Assert.True(shadow.HoldsBackComskip);

        // Without history there is nothing better to go by.
        var bare = new AudioShadow([]);
        bare.Analysed([new Break(500, 600)], Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("logo=none\n"));
        Assert.False(bare.HoldsBackComskip);
    }

    [Fact]
    public void AClipThatClosedBreaksBeforeOpensOneThatStartsWithIt()
    {
        // Sponsors swap ends: the clip heard here closed the stored breaks (an end edge just after it),
        // but nothing was open, so it opens this one.
        var rows = ShadowDecision.Decide(null, null, Evidence([Advert(2410, 2420)], [new AudioEdge(2427, false)]), 20, heard: 2430);
        Assert.Equal(new Break(2410, 2420), rows.Single().Break);

        // Once the break is over, a row that short is not a break.
        Assert.Empty(ShadowDecision.Decide(null, null, Evidence([Advert(2410, 2420)], [new AudioEdge(2427, false)]), 20, heard: 2600));
    }

    [Fact]
    public void AStatusThatCannotBeReadKeepsTheLastOne()
    {
        var dir = Directory.CreateTempSubdirectory("comseg-status-").FullName;
        try
        {
            var path = Path.Combine(dir, "rec.master.status");
            var last = Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Parse("logo=none\n");

            // None written: an older build, whatever came before.
            Assert.Null(Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Read(path, last));

            // Written but making no sense: the last one stands.
            File.WriteAllText(path, "frames=12\n");
            Assert.Same(last, Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Read(path, last));

            File.WriteAllText(path, "logo=found\n");
            Assert.False(Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Read(path, last)!.WithoutLogo);

            // There but not readable (a folder where the file should be stands in for an access error).
            File.Delete(path);
            Directory.CreateDirectory(path);
            Assert.Same(last, Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Read(path, last));

            // Its folder gone: nothing written.
            Assert.Null(Jellyfin.Plugin.Comseg.Comskip.AnalysisStatus.Read(Path.Combine(dir, "gone", "rec.master.status"), last));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AShortComskipRowIsNotSparedForBeingRecent()
    {
        // Comskip alone, 10 s long, ending near the edge: under the shortest length, and no audio says a break is on air.
        Assert.Empty(ShadowDecision.Decide([new Break(2410, 2420)], null, Evidence([], []), 20, heard: 2430));
    }

    [Fact]
    public void ANewAnalysisReachesTheRowsWithoutNewAudio()
    {
        var shadow = new AudioShadow([]);
        shadow.Hear(0, AudioMatchTests.Noise(Fingerprint.ItemAt(700), 21));
        shadow.Decide(20);
        Assert.Empty(shadow.Rows);

        // Fingerprinting fails from here on; Comskip still reports a break.
        shadow.Analysed([new Break(500, 600)]);
        Assert.True(shadow.Decide(20));
        Assert.Equal(new Break(500, 600), shadow.Rows.Single().Break);
    }

    [Fact]
    public void ABreakOpenedByAnEdgeClipBridgesAdvertsNotHeardBefore()
    {
        // Opened by its sponsor clip, two minutes of adverts not heard before, then its closing clip.
        var edged = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(150, 180), Advert(300, 320)], [new AudioEdge(98, true), new AudioEdge(322, false)]), 20);
        Assert.Equal([new DecidedRow(new Break(98, 322), RowSource.Audio)], edged);

        // The same gap without an edge clip at the start: two breaks.
        var plain = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(150, 180), Advert(300, 320), Advert(330, 345)]), 20);
        Assert.Equal([new Break(100, 180), new Break(300, 345)], plain.Select(r => r.Break));
    }

    [Fact]
    public void NoBridgeCrossesProgrammeAudioOrMakesABreakOverSixMinutes()
    {
        var programme = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(150, 180), new AudioSpan(220, 232, AudioKind.Programme), Advert(300, 320)], [new AudioEdge(98, true), new AudioEdge(322, false)]), 20);
        Assert.Equal([new Break(98, 180), new Break(300, 320)], programme.Select(r => r.Break));

        var tooLong = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(150, 200), Advert(250, 300), Advert(450, 470)], [new AudioEdge(98, true), new AudioEdge(472, false)]), 20);
        Assert.Equal([new Break(98, 300), new Break(450, 470)], tooLong.Select(r => r.Break));
    }

    [Fact]
    public void ABreakThatClosedOnAnEdgeClipBridgesNothing()
    {
        // One bumper opens and closes every break, as on some channels: the first break closes at 230 s, and the
        // next opens 150 s later on the same clip, which so also carries end edges.
        AudioEdge[] edges = [new(98, true), new(103, false), new(230, false), new(378, true), new(382, false), new(385, false)];
        var rows = ShadowDecision.Decide(null, null, Evidence([Advert(100, 110), Advert(130, 228), Advert(380, 390), Advert(400, 460)], edges), 20);
        Assert.Equal([new Break(98, 230), new Break(378, 460)], rows.Select(r => r.Break));
    }

    [Fact]
    public void ABridgeIsMeasuredFromTheBreaksImpliedEdges()
    {
        // The close at 125 is 35 s after the break's implied start at 90, though 25 s after its first advert.
        var closed = ShadowDecision.Decide(null, null, Evidence([Advert(100, 125), Advert(250, 275)], [new AudioEdge(90, true), new AudioEdge(125, false), new AudioEdge(277, false)]), 20);
        Assert.Equal([new Break(90, 125), new Break(250, 275)], closed.Select(r => r.Break));

        // From the implied start at 40 to the implied end at 452 is over six minutes.
        var tooLong = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(250, 280), Advert(430, 450)], [new AudioEdge(40, true), new AudioEdge(452, false)]), 20);
        Assert.Equal([new Break(40, 280), new Break(430, 450)], tooLong.Select(r => r.Break));
    }

    [Fact]
    public void ProgrammeAudioSinceTheOpeningClipStopsABridge()
    {
        var rows = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), new AudioSpan(140, 150, AudioKind.Programme), Advert(160, 180), Advert(300, 320)], [new AudioEdge(98, true), new AudioEdge(322, false)]), 20);
        Assert.Equal([new Break(98, 140), new Break(150, 180), new Break(300, 320)], rows.Select(r => r.Break));
    }

    [Fact]
    public void AnEndEdgeWithMoreAdvertsAfterItClosesNothing()
    {
        // An advert that ended a stored break, mid-break here: adverts follow within a minute, then new ones.
        var rows = ShadowDecision.Decide(null, null, Evidence([Advert(100, 130), Advert(150, 180), Advert(230, 250), Advert(400, 420)], [new AudioEdge(98, true), new AudioEdge(182, false), new AudioEdge(422, false)]), 20);
        Assert.Equal([new Break(98, 422)], rows.Select(r => r.Break));
    }

    [Fact]
    public void ARepeatOfAudioFirstHeardInAComskipBreakIsNotProgramme()
    {
        // Audio first aired at 400 s, which the rows left out, airs again at 1000 s.
        var live = AudioMatchTests.Noise(Fingerprint.ItemAt(1200), 31);
        live.AsSpan(Fingerprint.ItemAt(400), Fingerprint.ItemAt(30)).CopyTo(live.AsSpan(Fingerprint.ItemAt(1000)));
        Break[] rows = [new(100, 150)];

        AudioEvidence Hear(IReadOnlyList<Break>? unsure)
        {
            var listener = new AudioListener([]);
            var heard = 0;
            foreach (var t in new[] { 600.0, 900, 1020, 1040, 1100 })
            {
                var to = Fingerprint.ItemAt(t);
                listener.Hear(heard, live.AsSpan(heard, to - heard));
                heard = to;
                listener.Search(rows, unsure);
            }

            return listener.Evidence;
        }

        var programme = Assert.Single(Hear(null).Programme);
        Assert.InRange(programme.Start, 999, 1001);
        Assert.Empty(Hear([new Break(390, 450)]).Programme);
    }
}
