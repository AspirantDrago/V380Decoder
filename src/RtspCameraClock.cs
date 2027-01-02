namespace V380Decoder.src;

// The undocumented 64-bit header field behaves like a millisecond counter
// in observed H.264/H.265 + IMA streams. This is a relative clock, not UTC
// or a verified sensor capture timestamp. All times here are elapsed
// TimeSpan ticks, under the owning RtspMediaClock's lock.
internal sealed class RtspCameraClock
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const long MinObservation = 2000 * Ms;
    private const long MaxObservation = 6000 * Ms;
    private const long MaxTrackGap = 1000 * Ms;
    private const long MaxRateError = 200 * Ms; // initial source/receipt clock validation
    private const long MaxAudioCadenceWindowError = 400 * Ms; // rolling decoded duration vs. source clock
    private const long MaxAudioDriftError = 250 * Ms; // cumulative deficit
    private const long MaxAudioDriftCredit = 200 * Ms; // cumulative surplus cap, independent of deficit limit
    private const long MaxInitialSkew = 150 * Ms;
    private const long MaxBehind = 500 * Ms;
    private const long MaxAhead = 100 * Ms;
    // Bound subtraction and multiplication even for arbitrary wire values.
    internal const ulong MaxRelativeMs = 365UL * 24 * 3600 * 1000;

    private const int MaxConsecutiveZeroAudioDeltas = 2;

    private struct Track
    {
        internal int Count;
        internal long FirstSource, FirstReceipt, LastSource, LastReceipt;
        internal int ConsecutiveZeroDeltas;
        internal long Offset => LastReceipt - LastSource;
        internal bool Confirmed => Count >= 10 &&
            LastSource - FirstSource >= MinObservation &&
            LastReceipt - FirstReceipt >= MinObservation &&
            Math.Abs((LastSource - FirstSource) - (LastReceipt - FirstReceipt)) <= MaxRateError;
    }

    private Track video, audio;
    private readonly RtspAudioClockHistory audioHistory = new();
    private readonly RtspAudioCadenceWindow audioCadence = new(MaxAudioDriftCredit);
    private ulong origin;
    private long offset;
    internal bool Active { get; private set; }
    internal CameraClockDiagnostic LastRejection { get; private set; }

    internal void Reset()
    {
        ResetValidation();
        audioHistory.Clear();
    }

    // An automatic rejection starts a new validation trial, but the history
    // remains continuous until the media source itself is explicitly reset.
    private void ResetValidation()
    {
        video = audio = default;
        audioCadence.Clear();
        origin = 0;
        offset = 0;
        Active = false;
        LastRejection = default;
    }

    private static long AudioDurationTicks(uint samples) =>
        (long)samples * TimeSpan.TicksPerSecond / RtspMediaClock.AudioRate;

    internal long Map(bool isVideo, ulong? sourceMs, long receipt, uint audioSamples = 0)
    {
        if (isVideo || audioSamples == 0)
            return MapCore(isVideo, sourceMs, receipt, audioSamples, out _, out _);

        long leadBefore = audioCadence.BalanceTicks;
        long driftBefore = audioCadence.SustainedBalanceTicks;
        bool wasActive = Active;
        long mapped = MapCore(false, sourceMs, receipt, audioSamples,
            out long? leadAfter, out long? driftAfter);
        audioHistory.Add(sourceMs, receipt, audioSamples, AudioDurationTicks(audioSamples),
            leadBefore, leadAfter, wasActive, LastRejection.Reason, driftBefore, driftAfter);
        return mapped;
    }

    internal string DescribeAudioHistory() => audioHistory.Count == 0 ? null : audioHistory.Describe();

    private long MapCore(bool isVideo, ulong? sourceMs, long receipt, uint audioSamples,
        out long? leadAfter, out long? driftAfter)
    {
        leadAfter = driftAfter = null;
        // Missing/unsupported timestamps invalidate both tracks. Never use
        // a clock that is confirmed by only one track for A/V synchronization.
        LastRejection = default;
        if (sourceMs is null or 0)
        {
            ResetValidation();
            LastRejection = new(sourceMs.HasValue ? CameraClockReason.ZeroTimestamp :
                CameraClockReason.MissingTimestamp, isVideo);
            return receipt;
        }

        ulong raw = sourceMs.Value;
        if (origin == 0) origin = raw;
        ulong magnitude = raw >= origin ? raw - origin : origin - raw;
        if (magnitude > MaxRelativeMs)
            return Restart(isVideo, raw, receipt,
                new(CameraClockReason.RelativeRange, isVideo, magnitude, MaxRelativeMs));

        long source = (long)magnitude * Ms;
        if (raw < origin) source = -source;
        ref Track current = ref (isVideo ? ref video : ref audio);
        ref Track other = ref (isVideo ? ref audio : ref video);
        if (current.Count != 0)
        {
            long delta = source - current.LastSource;
            // A batch can contain three decoded audio blocks with one timestamp.
            // Count zero intervals per track so interleaved video cannot reset the run.
            if (delta < 0 || (delta == 0 &&
                (isVideo || audioSamples == 0 || current.ConsecutiveZeroDeltas >= MaxConsecutiveZeroAudioDeltas)))
            {
                // Capture audio context before restarting, without updating
                // cadence for the rejected source timestamp.
                CameraClockAudioDiagnostic? audioDiagnostic = !isVideo && audioSamples != 0
                    ? new CameraClockAudioDiagnostic(audioSamples, AudioDurationTicks(audioSamples),
                        delta, receipt - current.LastReceipt, audioCadence.BalanceTicks,
                        SustainedBeforeTicks: audioCadence.SustainedBalanceTicks)
                    : null;
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.NonIncreasing, isVideo, delta, 0,
                        audioDiagnostic));
            }
            if (delta > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.SourceGap, isVideo, delta, MaxTrackGap));
            long arrival = receipt - current.LastReceipt;
            if (arrival < 0)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.ReceiptBackwards, isVideo, arrival, 0));
            if (arrival > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.ReceiptGap, isVideo, arrival, MaxTrackGap));
            current.ConsecutiveZeroDeltas = delta == 0 ? current.ConsecutiveZeroDeltas + 1 : 0;
        }
        if (other.Count != 0)
        {
            long stale = receipt - other.LastReceipt;
            if (stale > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.OtherTrackStale, isVideo, stale, MaxTrackGap));
            long skew = Math.Abs(receipt - source - other.Offset);
            if (skew > MaxBehind)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.CrossTrackSkew, isVideo, skew, MaxBehind));
        }

        // Compare durations over a bounded rolling window instead of
        // discarding the time surplus from a long interval before a burst.
        // Real missing-audio gaps remain allowed; window surplus expires
        // after 64 intervals. A separate bounded signed balance detects
        // sustained drift below the rolling-window threshold.
        if (!isVideo && current.Count != 0 && audioSamples != 0)
        {
            long duration = AudioDurationTicks(audioSamples);
            long sourceDelta = source - current.LastSource;
            long leadBefore = audioCadence.BalanceTicks;
            long sustainedBefore = audioCadence.SustainedBalanceTicks;
            long balance = audioCadence.Add(duration, sourceDelta);
            leadAfter = balance;
            long sustained = audioCadence.SustainedBalanceTicks;
            driftAfter = sustained;

            // Do not reject an incomplete startup window in the middle of
            // a burst. Enforce the bound once the window is full, before
            // initial confirmation is possible, and throughout active mode.
            bool ready = audioCadence.IsFull || Active ||
                (source - current.FirstSource >= MinObservation &&
                    receipt - current.FirstReceipt >= MinObservation);
            bool windowExceeded = balance > MaxAudioCadenceWindowError;
            bool driftExceeded = sustained > MaxAudioDriftError;
            if (ready && (windowExceeded || driftExceeded))
            {
                // Preserve observed_ms semantics (rolling balance if it
                // exceeded the limit, otherwise the cumulative balance).
                long observed = windowExceeded ? balance : sustained;
                long limit = windowExceeded ? MaxAudioCadenceWindowError : MaxAudioDriftError;
                string scope = windowExceeded ? (driftExceeded ? "both" : "window") : "drift";
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.AudioCadence, isVideo, observed,
                        limit, new CameraClockAudioDiagnostic(audioSamples, duration,
                            sourceDelta, receipt - current.LastReceipt, leadBefore,
                            balance, sustainedBefore, sustained, scope,
                            MaxAudioCadenceWindowError, MaxAudioDriftError)));
            }
        }

        if (current.Count == 0)
        {
            current.FirstSource = source;
            current.FirstReceipt = receipt;
        }
        // Saturate: counters must not overflow on long-running streams.
        if (current.Count < 10) current.Count++;
        current.LastSource = source;
        current.LastReceipt = receipt;

        if (!Active)
        {
            if (video.Confirmed && audio.Confirmed &&
                Math.Abs(video.Offset - audio.Offset) <= MaxInitialSkew)
            {
                // Pick the earlier of the two server-time anchors. No
                // additional playout delay or synthetic packets are added.
                offset = Math.Min(video.Offset, audio.Offset);
                Active = true;
            }
            else
            {
                // A stream with wrong units or a different A/V epoch cannot
                // accumulate unlimited evidence; start a fresh trial.
                long observation = Math.Max(receipt - current.FirstReceipt, source - current.FirstSource);
                if (observation > MaxObservation)
                    return Restart(isVideo, raw, receipt,
                        CameraClockDiagnostic.Relative(CameraClockReason.ObservationTimeout, isVideo, observation, MaxObservation));
                return receipt;
            }
        }

        long mapped = source + offset;
        if (mapped < 0)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedNegative, isVideo, mapped, 0));
        if (mapped - receipt > MaxAhead)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedAhead, isVideo, mapped - receipt, MaxAhead));
        if (receipt - mapped > MaxBehind)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedBehind, isVideo, receipt - mapped, MaxBehind));
        return mapped;
    }

    private long Restart(bool isVideo, ulong raw, long receipt, CameraClockDiagnostic diagnostic)
    {
        ResetValidation();
        LastRejection = diagnostic;
        origin = raw;
        ref Track current = ref (isVideo ? ref video : ref audio);
        current.Count = 1;
        current.FirstReceipt = current.LastReceipt = receipt;
        return receipt;
    }
}
