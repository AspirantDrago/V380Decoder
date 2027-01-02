using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspCameraClockDiagnosticsTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const ulong Epoch = 1_700_000_000_000;

    private sealed class ManualTime : TimeProvider
    {
        private long ticks;
        private DateTimeOffset wall = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => wall;
        internal void At(long milliseconds) => ticks = milliseconds * Ms;
        internal void JumpWall(TimeSpan interval) => wall += interval;
    }

    private static RtspCameraClock Confirm()
    {
        var clock = new RtspCameraClock();
        for (long i = 0; i <= 2000; i += 40)
        {
            Assert.Equal(i * Ms, clock.Map(true, Epoch + (ulong)i, i * Ms));
            Assert.Equal(i * Ms, clock.Map(false, Epoch + (ulong)i, i * Ms, 320));
        }
        Assert.True(clock.Active);
        Assert.Equal(CameraClockReason.None, clock.LastRejection.Reason);
        return clock;
    }

    [Theory]
    [InlineData((int)CameraClockReason.MissingTimestamp, null, 2040, 0, true, null, null)]
    [InlineData((int)CameraClockReason.ZeroTimestamp, 0UL, 2040, 0, true, null, null)]
    [InlineData((int)CameraClockReason.RelativeRange, ulong.MaxValue, 2040, 0, true, null, 31536000000d)]
    [InlineData((int)CameraClockReason.NonIncreasing, Epoch + 2000, 2040, 0, true, 0d, 0d)]
    [InlineData((int)CameraClockReason.NonIncreasing, Epoch + 1998, 2040, 0, true, -2d, 0d)]
    [InlineData((int)CameraClockReason.SourceGap, Epoch + 3041, 2040, 0, true, 1041d, 1000d)]
    [InlineData((int)CameraClockReason.ReceiptBackwards, Epoch + 2040, 1999, 0, true, -1d, 0d)]
    [InlineData((int)CameraClockReason.ReceiptGap, Epoch + 2040, 3041, 0, true, 1041d, 1000d)]
    [InlineData((int)CameraClockReason.CrossTrackSkew, Epoch + 2040, 2600, 0, true, 560d, 500d)]
    [InlineData((int)CameraClockReason.AudioCadence, Epoch + 2040, 2040, 4000, false, 460d, 400d)]
    [InlineData((int)CameraClockReason.MappedAhead, Epoch + 2160, 2040, 0, true, 120d, 100d)]
    public void RejectionExplainsExactExistingFallback(int reasonCode, ulong? source,
        long receipt, uint samples, bool video, double? observed, double? limit)
    {
        var reason = (CameraClockReason)reasonCode;
        var clock = Confirm();
        Assert.Equal(receipt * Ms, clock.Map(video, source, receipt * Ms, samples));
        Assert.False(clock.Active);
        var diagnostic = clock.LastRejection;
        Assert.Equal(reason, diagnostic.Reason);
        Assert.Equal(video, diagnostic.Video);
        if (reason != CameraClockReason.RelativeRange)
            Assert.Equal(observed, diagnostic.ObservedMs);
        else
            Assert.True(diagnostic.ObservedMs > limit);
        Assert.Equal(limit, diagnostic.LimitMs);
        // No absolute source counter should appear in formatted diagnostics.
        Assert.DoesNotContain(Epoch.ToString(), diagnostic.Describe());
    }

    [Fact]
    public void AudioCadenceDiagnosticsShowAccumulatedLeadAndReceiptDelta()
    {
        var clock = Confirm();
        // 505 decoded samples = 63.125 ms, while source time advances by 40 ms.
        for (long i = 2040; i <= 2400; i += 40)
        {
            clock.Map(true, Epoch + (ulong)i, i * Ms);
            clock.Map(false, Epoch + (ulong)i, i * Ms, 505);
            Assert.True(clock.Active);
        }

        clock.Map(true, Epoch + 2440, 2440 * Ms);
        Assert.Equal(2444 * Ms, clock.Map(false, Epoch + 2440, 2444 * Ms, 505));
        Assert.False(clock.Active);
        var diagnostic = clock.LastRejection;
        Assert.Equal(CameraClockReason.AudioCadence, diagnostic.Reason);
        Assert.Equal(254.375d, diagnostic.ObservedMs);
        Assert.Equal(250d, diagnostic.LimitMs);
        Assert.Equal("reason=AudioCadence track=audio observed_ms=254.375 limit_ms=250" +
            " audio_samples=505 audio_duration_ms=63.125 source_delta_ms=40" +
            " receipt_delta_ms=44 audio_lead_before_ms=231.25" +
            " cadence_scope=drift window_balance_ms=254.375 drift_before_ms=231.25 drift_after_ms=254.375 window_limit_ms=400 drift_limit_ms=250", diagnostic.Describe());
        Assert.EndsWith("505,63.125,40,44,231.25,254.375,camera,AudioCadence,231.25,254.375", clock.DescribeAudioHistory());
    }

    [Fact]
    public void DriftThresholdAllowsExactly250Ms()
    {
        var clock = Confirm();
        for (long i = 2040; i <= 2200; i += 40)
        {
            clock.Map(true, Epoch + (ulong)i, i * Ms);
            clock.Map(false, Epoch + (ulong)i, i * Ms, 720);
            Assert.True(clock.Active);
        }

        clock.Map(true, Epoch + 2240, 2240 * Ms);
        clock.Map(false, Epoch + 2240, 2240 * Ms, 321);
        Assert.False(clock.Active);
        Assert.Equal(CameraClockReason.AudioCadence, clock.LastRejection.Reason);
        Assert.Equal(250.125d, clock.LastRejection.ObservedMs);
        Assert.Equal(250d, clock.LastRejection.LimitMs);
        Assert.Contains("audio_lead_before_ms=250", clock.LastRejection.Describe());
        Assert.Contains("cadence_scope=drift", clock.LastRejection.Describe());
    }

    [Theory]
    [InlineData(2040, 0, true, "149.375")]
    [InlineData(2039, -1, true, "149.375")]
    [InlineData(2039, -1, false, "23.125")]
    public void StalledOrBackwardAudioShowsContextWithoutApplyingCadence(int source, int delta,
        bool repeatFirst, string leadBefore)
    {
        var clock = Confirm();
        clock.Map(true, Epoch + 2040, 2040 * Ms);
        clock.Map(false, Epoch + 2040, 2040 * Ms, 505);
        Assert.True(clock.Active);

        long receipt = 2080;
        if (repeatFirst)
        {
            clock.Map(true, Epoch + 2080, 2080 * Ms);
            clock.Map(false, Epoch + 2040, 2080 * Ms, 505);
            Assert.True(clock.Active);
            Assert.EndsWith("505,63.125,0,40,23.125,86.25,camera,None,23.125,86.25",
                clock.DescribeAudioHistory());
            clock.Map(true, Epoch + 2120, 2120 * Ms);
            clock.Map(false, Epoch + 2040, 2120 * Ms, 505);
            Assert.True(clock.Active);
            Assert.EndsWith("505,63.125,0,40,86.25,149.375,camera,None,86.25,149.375",
                clock.DescribeAudioHistory());
            receipt += 80;
        }
        clock.Map(true, Epoch + (ulong)receipt, receipt * Ms);
        clock.Map(false, Epoch + (ulong)source, receipt * Ms, 505);
        Assert.False(clock.Active);
        var diagnostic = clock.LastRejection;
        Assert.Equal(CameraClockReason.NonIncreasing, diagnostic.Reason);
        Assert.Equal((double)delta, diagnostic.ObservedMs);
        Assert.Equal(0d, diagnostic.LimitMs);
        Assert.Equal($"reason=NonIncreasing track=audio observed_ms={delta} limit_ms=0" +
            " audio_samples=505 audio_duration_ms=63.125" +
            $" source_delta_ms={delta} receipt_delta_ms=40 audio_lead_before_ms={leadBefore}" +
            $" drift_before_ms={leadBefore}",
            diagnostic.Describe());
        Assert.EndsWith($"505,63.125,{delta},40,{leadBefore},na,camera,NonIncreasing,{leadBefore},na",
            clock.DescribeAudioHistory());
    }

    [Fact]
    public void AudioHistoryRetainsAdjacentObservationsAcrossAudioAndVideoRejections()
    {
        var clock = Confirm();
        clock.Map(false, Epoch + 2040, 2040 * Ms, 505);
        clock.Map(false, Epoch + 2040, 2080 * Ms, 505);
        Assert.True(clock.Active);
        clock.Map(false, Epoch + 2040, 2120 * Ms, 505);
        Assert.True(clock.Active);
        clock.Map(false, Epoch + 2040, 2160 * Ms, 505);
        Assert.False(clock.Active);
        clock.Map(false, Epoch + 2070, 2180 * Ms, 505);
        Assert.EndsWith("505,63.125,0,40,149.375,na,camera,NonIncreasing,149.375,na;" +
            "505,63.125,30,20,0,33.125,receipt,None,0,33.125", clock.DescribeAudioHistory());

        clock = Confirm();
        clock.Map(true, Epoch + 2000, 2040 * Ms);
        Assert.False(clock.Active);
        clock.Map(false, Epoch + 2040, 2040 * Ms, 320);
        // Audio deltas remain available even though a video rejection reset
        // the validator's audio track and no audio cadence was evaluated.
        Assert.EndsWith("320,40,40,40,0,na,receipt,None,0,na", clock.DescribeAudioHistory());
        Assert.DoesNotContain(Epoch.ToString(), clock.DescribeAudioHistory());

        clock.Reset();
        Assert.Null(clock.DescribeAudioHistory());
        clock.Map(false, Epoch + 5000, 5000 * Ms, 320);
        Assert.EndsWith("320,40,na,na,0,na,receipt,None,0,na", clock.DescribeAudioHistory());
    }

    [Fact]
    public void LoggedAudioBurstPassesWith47MsNetDeficitInsteadOf219_75MsLead()
    {
        // Source deltas from a real 32-block failure window. Use matching
        // server/video timing here to isolate the audio-cadence validation.
        int[] deltas = [28, 13, 101, 109, 49, 27, 73, 112, 20, 54, 75, 100,
            31, 109, 20, 100, 20, 111, 19, 19, 104, 137, 21, 18, 81, 263,
            18, 37, 1, 33, 38, 32];
        var clock = Confirm();
        long t = 2000;
        foreach (int delta in deltas)
        {
            t += delta;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            Assert.Equal(t * Ms, clock.Map(false, Epoch + (ulong)t, t * Ms, 505));
            Assert.True(clock.Active);
            Assert.Equal(CameraClockReason.None, clock.LastRejection.Reason);
        }
        Assert.EndsWith("505,63.125,32,32,15.875,47,camera,None,15.875,47", clock.DescribeAudioHistory());
    }

    [Fact]
    public void LongerWindowRetainsSurplusFromPrevious32Intervals()
    {
        // Field failure: the last 32 intervals alone had a 272 ms deficit.
        // Reconstruct the preceding 32 from the logged rolling balances
        // using constant 505-sample blocks. The combined deficit is 99 ms.
        int[] deltas = [20, 80, 21, 139, 22, 67, 22, 120, 37, 82, 40, 82, 45, 114, 39, 81,
            41, 38, 61, 108, 31, 90, 41, 69, 23, 40, 139, 58, 20, 20, 281, 122,
            48, 61, 19, 50, 24, 52, 13, 47, 14, 130, 19, 20, 80, 110, 21, 19,
            120, 111, 19, 24, 107, 110, 19, 20, 130, 110, 20, 48, 54, 48, 59, 22];
        var clock = Confirm();
        long t = 2000;
        foreach (int delta in deltas)
        {
            t += delta;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            Assert.Equal(t * Ms, clock.Map(false, Epoch + (ulong)t, t * Ms, 505));
            Assert.True(clock.Active);
            Assert.Equal(CameraClockReason.None, clock.LastRejection.Reason);
        }

        Assert.StartsWith("count=64 columns=", clock.DescribeAudioHistory());
        Assert.EndsWith("505,63.125,22,22,57.875,99,camera,None,57.875,99",
            clock.DescribeAudioHistory());
    }

    [Fact]
    public void Logged64IntervalBurstPassesWith305MsWindowAnd117_5MsDrift()
    {
        // A 305 ms window deficit recorded with 505-sample blocks. Supply
        // bounded credit from a preceding genuine gap, with matching
        // receipt/video timing to isolate the cadence guards.
        int[] deltas = [34, 66, 69, 96, 1, 22, 1, 79, 37, 38, 22, 48, 18, 36, 75, 89,
            24, 23, 115, 142, 15, 22, 59, 22, 143, 37, 118, 52, 18, 19, 124, 16,
            102, 18, 131, 26, 73, 140, 23, 18, 94, 36, 81, 19, 108, 39, 103, 23,
            77, 46, 109, 14, 111, 59, 60, 22, 149, 36, 57, 35, 44, 34, 136, 32];
        var clock = Confirm();
        long t = 2000;
        void Observe(int delta, uint samples)
        {
            t += delta;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            Assert.Equal(t * Ms, clock.Map(false, Epoch + (ulong)t, t * Ms, samples));
            Assert.True(clock.Active);
            Assert.Equal(CameraClockReason.None, clock.LastRejection.Reason);
        }

        Observe(300, 320);
        foreach (int delta in deltas) Observe(delta, 505);
        Assert.EndsWith("505,63.125,32,32,13.875,305,camera,None,86.375,117.5",
            clock.DescribeAudioHistory());
    }

    [Fact]
    public void Exact400MsWindowIsAllowedButWindowRejectsIndependentlyOfDrift()
    {
        var clock = Confirm();
        long t = 2000;
        void Observe(int delta, uint samples)
        {
            t += delta;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            clock.Map(false, Epoch + (ulong)t, t * Ms, samples);
        }
        // A genuine gap supplies capped cumulative credit. Age its
        // surplus out of the sliding window while keeping that credit.
        Observe(300, 320);
        // Even with the larger deficit limit, surplus credit stays capped at 200 ms.
        Assert.EndsWith("320,40,300,300,0,-260,camera,None,0,-200",
            clock.DescribeAudioHistory());
        for (int i = 0; i < 64; i++) Observe(40, 320);
        for (int i = 0; i < 10; i++)
        {
            Observe(40, 640);
            Assert.True(clock.Active);
        }
        Assert.EndsWith("640,80,40,40,360,400,camera,None,160,200",
            clock.DescribeAudioHistory());

        Observe(40, 321);
        Assert.False(clock.Active);
        Assert.Equal(CameraClockReason.AudioCadence, clock.LastRejection.Reason);
        Assert.Equal(400.125d, clock.LastRejection.ObservedMs);
        Assert.Equal(400d, clock.LastRejection.LimitMs);
        Assert.EndsWith("cadence_scope=window window_balance_ms=400.125 drift_before_ms=200 drift_after_ms=200.125 window_limit_ms=400 drift_limit_ms=250",
            clock.LastRejection.Describe());
        Assert.EndsWith("321,40.125,40,40,400,400.125,camera,AudioCadence,200,200.125",
            clock.DescribeAudioHistory());
    }

    [Fact]
    public void StartupBurstCanBeCompensatedBeforeCameraClockConfirmation()
    {
        var clock = new RtspCameraClock();
        long t = 0;
        void Observe(int delta)
        {
            t += delta;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            clock.Map(false, Epoch + (ulong)t, t * Ms, 505);
            Assert.Equal(CameraClockReason.None, clock.LastRejection.Reason);
        }

        // A short startup burst temporarily exceeds 200 ms, but its deficit
        // is repaid before the first full window or possible confirmation.
        Observe(0);
        for (int i = 0; i < 6; i++) Observe(20);
        Assert.False(clock.Active);
        Assert.EndsWith("505,63.125,20,20,215.625,258.75,receipt,None,215.625,258.75",
            clock.DescribeAudioHistory());
        Observe(263);
        for (int i = 0; i < 40; i++) Observe(i % 8 == 7 ? 64 : 63);
        Assert.True(clock.Active);
    }

    [Fact]
    public void IncompleteWindowStillRejectsSustainedDeficitBeforeConfirmation()
    {
        var clock = new RtspCameraClock();
        for (int i = 0; i <= 10; i++)
        {
            long t = i * 210;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            clock.Map(false, Epoch + (ulong)t, t * Ms, 2000);
            Assert.False(clock.Active);
        }
        Assert.Equal(CameraClockReason.AudioCadence, clock.LastRejection.Reason);
        Assert.Equal(400d, clock.LastRejection.ObservedMs);
        Assert.Equal(250d, clock.LastRejection.LimitMs);
        Assert.Contains("cadence_scope=drift", clock.LastRejection.Describe());
    }

    [Fact]
    public void SmallSustainedAudioDeficitIsNotHiddenByShortWindow()
    {
        var clock = Confirm();
        // One millisecond per block is only 64 ms in a full rolling window,
        // but would otherwise grow without limit in the RTP audio timeline.
        for (long i = 1; i <= 251; i++)
        {
            long t = 2000 + i * 40;
            clock.Map(true, Epoch + (ulong)t, t * Ms);
            clock.Map(false, Epoch + (ulong)t, t * Ms, 328);
            if (i <= 250) Assert.True(clock.Active);
        }
        Assert.False(clock.Active);
        Assert.Equal(CameraClockReason.AudioCadence, clock.LastRejection.Reason);
        Assert.Equal(251d, clock.LastRejection.ObservedMs);
        Assert.Equal(250d, clock.LastRejection.LimitMs);
        Assert.EndsWith("cadence_scope=drift window_balance_ms=64 drift_before_ms=250 drift_after_ms=251 window_limit_ms=400 drift_limit_ms=250",
            clock.LastRejection.Describe());
        Assert.EndsWith("328,41,40,40,64,64,camera,AudioCadence,250,251", clock.DescribeAudioHistory());
    }

    [Fact]
    public void ThirdRepeatRestartsTrialWithFreshCounter()
    {
        var clock = Confirm();
        for (int i = 1; i <= 6; i++)
        {
            clock.Map(false, Epoch + 2000, (2000 + i * 40) * Ms, 320);
            Assert.Equal(i % 3 == 0 ? CameraClockReason.NonIncreasing : CameraClockReason.None,
                clock.LastRejection.Reason);
            Assert.Equal(i < 3, clock.Active);
        }
    }

    [Fact]
    public void RepeatedAudioWithoutDecodedSamplesStillRejectsImmediately()
    {
        var clock = Confirm();
        clock.Map(false, Epoch + 2000, 2040 * Ms, 0);
        Assert.False(clock.Active);
        Assert.Equal(CameraClockReason.NonIncreasing, clock.LastRejection.Reason);
    }

    [Fact]
    public void TwoRepeatsPerBatchKeepExactRtpSampleCadence()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        Feed(clock, time, 0, 2000);
        uint Observe(int receipt, int source)
        {
            time.At(receipt);
            clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)receipt);
            uint timestamp = clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)source);
            Assert.True(clock.UsingCameraClock);
            return timestamp;
        }

        uint first = Observe(2040, 2040);
        uint repeated = Observe(2080, 2040);
        uint secondRepeat = Observe(2120, 2040);
        uint recovered = Observe(2160, 2160);
        uint anotherRepeat = Observe(2200, 2160);
        uint last = Observe(2240, 2160);
        Assert.Equal(320u, unchecked(repeated - first));
        Assert.Equal(320u, unchecked(secondRepeat - repeated));
        Assert.Equal(320u, unchecked(recovered - secondRepeat));
        Assert.Equal(320u, unchecked(anotherRepeat - recovered));
        Assert.Equal(320u, unchecked(last - anotherRepeat));
        Assert.Equal(0, clock.GetCameraClockMetrics().ValidationLosses);
    }

    [Fact]
    public void RejectedHistoryLoggingSharesExistingTrialRateLimit()
    {
        var diagnostics = new RtspCameraClockDiagnostics();
        var reason = new CameraClockDiagnostic(CameraClockReason.AudioCadence, false, 210, 200);
        Assert.True(diagnostics.Rejected(reason, 0, false));
        Assert.False(diagnostics.Rejected(reason, 14999 * Ms, false));
        Assert.True(diagnostics.Rejected(reason, 15000 * Ms, false));
        diagnostics.Activated(15001 * Ms);
        // A genuine validation loss is logged even inside the trial limit.
        Assert.True(diagnostics.Rejected(reason, 15002 * Ms, true));
        Assert.False(diagnostics.Rejected(reason, 15003 * Ms, false));
        var snapshot = diagnostics.Snapshot(15003 * Ms, false);
        Assert.Equal(4, snapshot.TrialRejections);
        Assert.Equal(1, snapshot.ValidationLosses);
        Assert.Equal(5, snapshot.Count(CameraClockReason.AudioCadence));
    }

    [Fact]
    public void AudioFailureDetailsAreRetainedInClockMetrics()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        Feed(clock, time, 0, 2000);
        time.At(2040);
        clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2040);
        clock.AudioTimestamp(4000, clock.Now, Epoch + 2040);
        var metrics = clock.GetCameraClockMetrics();

        Assert.Equal("receipt", metrics.Mode);
        Assert.Equal(1, metrics.LossCount(CameraClockReason.AudioCadence));
        Assert.Equal("reason=AudioCadence track=audio observed_ms=460 limit_ms=400" +
            " audio_samples=4000 audio_duration_ms=500 source_delta_ms=40" +
            " receipt_delta_ms=40 audio_lead_before_ms=0" +
            " cadence_scope=both window_balance_ms=460 drift_before_ms=0 drift_after_ms=460 window_limit_ms=400 drift_limit_ms=250", metrics.LastLoss);
        Assert.Equal(metrics.LastLoss, metrics.LastRejection);
        Assert.DoesNotContain(Epoch.ToString(), metrics.LastLoss);
    }

    [Fact]
    public void StaleOtherTrackAndTrialTimeoutAreDistinct()
    {
        var clock = Confirm();
        for (long i = 2040; i <= 3000; i += 40)
            clock.Map(true, Epoch + (ulong)i, i * Ms);
        Assert.Equal(3040 * Ms, clock.Map(true, Epoch + 3040, 3040 * Ms));
        Assert.Equal(CameraClockReason.OtherTrackStale, clock.LastRejection.Reason);
        Assert.Equal(1040d, clock.LastRejection.ObservedMs);
        clock.Reset();
        for (long i = 0; i <= 6040; i += 40)
            clock.Map(true, Epoch + (ulong)i, i * Ms);
        Assert.Equal(CameraClockReason.ObservationTimeout, clock.LastRejection.Reason);
        Assert.Equal(6040d, clock.LastRejection.ObservedMs);
        Assert.Equal(6000d, clock.LastRejection.LimitMs);
    }

    [Fact]
    public void GradualLagStillFailsAtOriginalBound()
    {
        var clock = Confirm();
        // Both tracks' arrival offsets rise gradually, staying within the
        // cross-track bound, until the established anchor is too far behind.
        for (long i = 1; i <= 5; i++)
        {
            long source = 2000 + i * 40, receipt = source + i * 100;
            Assert.Equal(source * Ms, clock.Map(true, Epoch + (ulong)source, receipt * Ms));
            Assert.Equal(source * Ms, clock.Map(false, Epoch + (ulong)source, receipt * Ms, 320));
            Assert.True(clock.Active);
        }
        Assert.Equal(2741 * Ms, clock.Map(true, Epoch + 2240, 2741 * Ms));
        Assert.Equal(CameraClockReason.MappedBehind, clock.LastRejection.Reason);
        Assert.Equal(501d, clock.LastRejection.ObservedMs);
        Assert.Equal(500d, clock.LastRejection.LimitMs);
    }

    private static void Feed(RtspMediaClock clock, ManualTime time, int start, int end)
    {
        for (int i = start; i <= end; i += 40)
        {
            time.At(i);
            clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)i);
            clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)i);
        }
    }

    [Fact]
    public void MonotonicModeDurationsAndCountersIncludeTrialAndExplicitReset()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        Feed(clock, time, 0, 2000);
        time.At(3000);
        time.JumpWall(TimeSpan.FromDays(-5));
        var active = clock.GetCameraClockMetrics();
        Assert.Equal("camera", active.Mode);
        Assert.Equal(1, active.Activations);
        Assert.Equal(1d, active.ActiveSeconds);
        Assert.Equal(3d, active.ElapsedSeconds);
        Assert.Equal(100d / 3, active.ActivePercent, 8);

        // A repeated source timestamp is prioritized over receipt gap, as
        // before; reading metrics cannot change the RTP clock or validation.
        clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2000);
        var loss = clock.GetCameraClockMetrics();
        Assert.Equal("receipt", loss.Mode);
        Assert.Equal(1, loss.Fallbacks);
        Assert.Equal(1, loss.ValidationLosses);
        Assert.Equal(0, loss.TrialRejections);
        Assert.Equal(1, loss.Count(CameraClockReason.NonIncreasing));
        Assert.Equal(1, loss.LossCount(CameraClockReason.NonIncreasing));
        Assert.Equal("reason=NonIncreasing track=video observed_ms=0 limit_ms=0", loss.LastLoss);
        Assert.Equal(1d, loss.ActiveSeconds);

        time.At(3040);
        clock.AudioTimestamp(320, clock.Now, 0);
        var trial = clock.GetCameraClockMetrics();
        Assert.Equal(1, trial.TrialRejections);
        Assert.Equal(1, trial.Count(CameraClockReason.ZeroTimestamp));
        Assert.Equal(0, trial.LossCount(CameraClockReason.ZeroTimestamp));
        Assert.Equal("reason=ZeroTimestamp track=audio", trial.LastRejection);
        Assert.Equal(loss.LastLoss, trial.LastLoss);
        Assert.Equal(0, loss.Count(CameraClockReason.ZeroTimestamp)); // immutable snapshot

        Feed(clock, time, 3080, 5080);
        time.At(6080);
        clock.SetCompatibilityTiming(true);
        var converted = clock.GetCameraClockMetrics();
        Assert.Equal("compatibility", converted.Mode);
        Assert.Equal(2, converted.Activations);
        Assert.Equal(2, converted.Fallbacks);
        Assert.Equal(1, converted.ValidationLosses);
        Assert.Equal(1, converted.Count(CameraClockReason.CompatibilityEncoder));
        Assert.Equal("reason=CompatibilityEncoder", converted.LastLoss);
        Assert.Equal(2d, converted.ActiveSeconds);
        Assert.Equal(100d * 2 / 6.08, converted.ActivePercent, 8);

        // Multiple explicit resets while already inactive do not count as
        // additional fallbacks. Compatibility samples bypass validation.
        clock.ResetSourceTiming(CameraClockReason.QualityChange);
        clock.AudioTimestamp(320, clock.Now);
        clock.SetCompatibilityTiming(false);
        var inactive = clock.GetCameraClockMetrics();
        Assert.Equal("receipt", inactive.Mode);
        Assert.Equal(2, inactive.Fallbacks);
        Assert.Equal(0, inactive.Count(CameraClockReason.QualityChange));
        Assert.Equal(1, inactive.TrialRejections);
    }

    [Fact]
    public void ServerDistinguishesQualityAndDisconnectResets()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        var server = new RtspServer(0, false, "", "") { MediaClock = clock };
        try
        {
            Feed(clock, time, 0, 2000);
            server.ResetForQualityChange();
            var quality = clock.GetCameraClockMetrics();
            Assert.Equal(1, quality.Count(CameraClockReason.QualityChange));
            Assert.Equal("reason=QualityChange", quality.LastLoss);
            Feed(clock, time, 2040, 4040);
            server.ResetForStreamDisconnect();
            var disconnect = clock.GetCameraClockMetrics();
            Assert.Equal(1, disconnect.Count(CameraClockReason.StreamDisconnect));
            Assert.Equal(2, disconnect.Fallbacks);
            Assert.Equal(0, disconnect.ValidationLosses);
            Assert.Equal("reason=StreamDisconnect", disconnect.LastLoss);
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public void DisabledModeDoesNotValidateOrCount()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0);
        Feed(clock, time, 0, 2000);
        clock.SetCompatibilityTiming(true);
        var disabled = clock.GetCameraClockMetrics();
        Assert.Equal("disabled", disabled.Mode);
        Assert.Equal(-1d, disabled.ActivePercent);
        Assert.Equal(0, disabled.Activations);
        Assert.Equal(0, disabled.Fallbacks);
        Assert.Equal(0, disabled.Count(CameraClockReason.MissingTimestamp));
        Assert.Equal("none", disabled.LastRejection);
    }

    [Fact]
    public void MetricsApiSnapshotMapsCameraClockCountersAndNeverExposesRawTimestamp()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        var server = new RtspServer(0, false, "", "") { MediaClock = clock };
        var monitoring = new CameraMonitoring(time);
        try
        {
            Feed(clock, time, 0, 2000);
            time.At(2040);
            clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2160);
            var metrics = monitoring.Snapshot("123", "Camera", "192.0.2.1", 8800, "LAN",
                new VideoStreamInfo(VideoCodec.H264, 1280, 720, 25), null, server, 8080, 8554);
            Assert.Equal("receipt", metrics.rtsp_camera_clock_mode);
            Assert.Equal(1, metrics.rtsp_camera_clock_activations_total);
            Assert.Equal(1, metrics.rtsp_camera_clock_fallbacks_total);
            Assert.Equal(1, metrics.rtsp_camera_clock_validation_losses_total);
            Assert.Equal(1, metrics.rtsp_camera_clock_rejected_mapped_ahead_total);
            Assert.Equal(1, metrics.rtsp_camera_clock_loss_mapped_ahead_total);
            Assert.Equal(0, metrics.rtsp_camera_clock_rejected_mapped_behind_total);
            Assert.Equal("reason=MappedAhead track=video observed_ms=120 limit_ms=100",
                metrics.rtsp_camera_clock_last_loss);
            Assert.Equal(metrics.rtsp_camera_clock_last_loss, metrics.rtsp_camera_clock_last_rejection);
            Assert.DoesNotContain(Epoch.ToString(), System.Text.Json.JsonSerializer.Serialize(metrics));
        }
        finally { server.Dispose(); }
    }
}
