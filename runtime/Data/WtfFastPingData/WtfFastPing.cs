using System;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace WTFnetApp
{
    public sealed class WtfFastPing
    {
        private const int NormalProbeIntervalMs = 350;
        private const int NormalPerTargetPeriodMs = 700;
        private const int NormalBaseProbeTimeoutMs = 700;
        private const int NormalMaxProbeTimeoutMs = 1800;
        private const int NormalStaleAfterMs = 3200;
        private const int NormalMissesBeforeDegrade = 7;

        private const int EvaluationProbeIntervalMs = 850;
        private const int EvaluationPerTargetPeriodMs = 1700;
        private const int EvaluationBaseProbeTimeoutMs = 1100;
        private const int EvaluationMaxProbeTimeoutMs = 2600;
        private const int EvaluationStaleAfterMs = 6500;
        private const int EvaluationMissesBeforeDegrade = 6;

        private const double StableAlpha = 0.30;
        private const double HugeSpikeStableAlpha = 0.10;
        private const double BaselineAlpha = 0.08;
        private const double JitterAlpha = 0.22;

        private const double SpikeDeltaMs = 18.0;
        private const double FloorSpikeDeltaMs = 22.0;
        private const double RelativeSpikeMultiplier = 1.42;

        private const double BaselineGoodJitterMs = 8.0;
        private const double BaselineGoodLossRate = 0.12;
        private const double BaselineGoodInstantDeltaMs = 16.0;

        private static readonly byte[] Payload = new byte[12] { 87, 84, 70, 70, 65, 83, 84, 80, 73, 78, 71, 33 };

        private readonly object sync = new object();

        private readonly ProbeTargetState primary = new ProbeTargetState("primary");
        private readonly ProbeTargetState secondary = new ProbeTargetState("secondary");

        private readonly Ping pingPrimary = new Ping();
        private readonly Ping pingSecondary = new Ping();

        private volatile bool running;
        private volatile bool evaluationMode;

        private Task probeLoopTask;
        private Task publishLoopTask;

        private string secondaryFallbackHost = "1.1.1.1";
        private double tunnelLatencyMs = -1;

        private FastPingState state = new FastPingState();
        private DateTime lastControlTimeoutUtc = DateTime.MinValue;
        private int controlTimeoutCount;
        private DateTime firstControlResultUtc = DateTime.MinValue;
        private DateTime lastControlSuccessUtc = DateTime.MinValue;
        private double lastControlRttMs = -1;
        private readonly byte[] controlOutcomes = new byte[16];
        private int controlOutcomeIndex;
        private int controlOutcomeCount;

        private DateTime evaluationModeSinceUtc = DateTime.MinValue;
        private DateTime lastPrimaryProbeUtc = DateTime.MinValue;
        private DateTime lastSecondaryProbeUtc = DateTime.MinValue;

        private bool evaluationWindowActive;
        private DateTime evaluationWindowStartedUtc = DateTime.MinValue;
        private DateTime evaluationWindowEffectiveStartUtc = DateTime.MinValue;
        private DateTime lastEvaluationBurstUtc = DateTime.MinValue;

        private EvaluationStats lastEvaluationStats = new EvaluationStats();

        private readonly EvaluationSample[] evaluationSamples = new EvaluationSample[512];
        private int evaluationSampleIndex;
        private int evaluationSampleCount;

        private const int EvaluationWarmupMs = 8000;
        private const int EvaluationBurstIntervalMs = 12000;
        private const int EvaluationBurstProbeDelayMs = 175;
        private const int EvaluationBurstExtraProbes = 2;

        private const int PublishIntervalMs = 250;

        public event Action<FastPingState> StateUpdated;

        public bool IsEvaluationMode
        {
            get { return evaluationMode; }
        }

        public static async Task<int> Ping(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return -1;

            try
            {
                using (var ping = new Ping())
                {
                    PingReply reply = await ping.SendPingAsync(host, 1000, Payload);
                    if (reply.Status == IPStatus.Success)
                        return (int)reply.RoundtripTime;
                }
            }
            catch
            {
            }

            return -1;
        }

        public void Start()
        {
            if (running)
                return;

            running = true;
            probeLoopTask = RunProbeLoop();
            publishLoopTask = RunPublishLoop();

            Logger.Log("fastping", "probe started");
        }

        public async Task StopAsync()
        {
            running = false;

            try
            {
                if (probeLoopTask != null)
                    await probeLoopTask;
            }
            catch
            {
            }

            try
            {
                if (publishLoopTask != null)
                    await publishLoopTask;
            }
            catch
            {
            }

            try { pingPrimary.Dispose(); } catch { }
            try { pingSecondary.Dispose(); } catch { }

            Logger.Log("fastping", "probe stopped");
        }

        public void SetEvaluationMode(bool enabled)
        {
            if (evaluationMode == enabled)
                return;

            evaluationMode = enabled;
            evaluationModeSinceUtc = DateTime.UtcNow;

            Logger.Log("fastping", "evaluation mode -> " + (enabled ? "on" : "off"));
        }

        public void BeginEvaluationWindow()
        {
            SetEvaluationMode(true);

            lock (sync)
            {
                evaluationWindowActive = true;
                evaluationWindowStartedUtc = DateTime.UtcNow;
                evaluationWindowEffectiveStartUtc = evaluationWindowStartedUtc.AddMilliseconds(EvaluationWarmupMs);
                lastEvaluationBurstUtc = DateTime.MinValue;

                evaluationSampleIndex = 0;
                evaluationSampleCount = 0;
                Array.Clear(evaluationSamples, 0, evaluationSamples.Length);

                Logger.Log("fastping", "evaluation window started");
            }
        }

        public EvaluationStats EndEvaluationWindow()
        {
            SetEvaluationMode(false);

            lock (sync)
            {
                evaluationWindowActive = false;
                lastEvaluationStats = BuildEvaluationStats_NoLock();
                Logger.Log(
                    "fastping",
                    "evaluation window ended | valid=" + lastEvaluationStats.IsValid +
                    " | success=" + lastEvaluationStats.SuccessCount +
                    " | timeout=" + lastEvaluationStats.TimeoutCount +
                    " | exception=" + lastEvaluationStats.ExceptionCount +
                    " | median=" + FormatEvalDouble(lastEvaluationStats.MedianMs) +
                    " | p90=" + FormatEvalDouble(lastEvaluationStats.P90Ms) +
                    " | jitter=" + FormatEvalDouble(lastEvaluationStats.JitterMs));

                return lastEvaluationStats.Clone();
            }
        }

        public EvaluationStats GetLastEvaluationStats()
        {
            lock (sync)
            {
                return lastEvaluationStats.Clone();
            }
        }

        public void UpdateTargets(string primaryHost, string secondaryHost = "1.1.1.1")
        {
            lock (sync)
            {
                if (!string.IsNullOrWhiteSpace(primaryHost) &&
                    !string.Equals(primary.Host, primaryHost, StringComparison.OrdinalIgnoreCase))
                {
                    primary.Reset(primaryHost);
                    lastPrimaryProbeUtc = DateTime.MinValue;
                    Logger.Log("fastping", "primary target -> " + primaryHost);
                }

                if (!string.IsNullOrWhiteSpace(secondaryHost))
                    secondaryFallbackHost = secondaryHost;

                string resolvedSecondary = secondaryFallbackHost;

                if (string.Equals(primaryHost, resolvedSecondary, StringComparison.OrdinalIgnoreCase))
                    resolvedSecondary = "8.8.8.8";

                if (!string.Equals(secondary.Host, resolvedSecondary, StringComparison.OrdinalIgnoreCase))
                {
                    secondary.Reset(resolvedSecondary);
                    lastSecondaryProbeUtc = DateTime.MinValue;
                    Logger.Log("fastping", "secondary target -> " + resolvedSecondary);
                }

                RecomputeState_NoLock();
            }
        }

        public void UpdateTunnelLatency(double latencyMs)
        {
            lock (sync)
            {
                tunnelLatencyMs = latencyMs > 0 ? latencyMs : -1;
                RecomputeState_NoLock();
            }
        }

        public FastPingState GetState()
        {
            lock (sync)
            {
                return state.Clone();
            }
        }

        // Control results are independent diagnostics. They must never overwrite
        // the FastPing miss streaks or weighted failure history used by the UI.
        // Control outcomes classify only an outstanding FastPing miss on the same host.
        public void ApplyControlProbeResult(string host, IPStatus? status, long rttMs)
        {
            if (string.IsNullOrWhiteSpace(host))
                return;

            lock (sync)
            {
                bool knownHost =
                    string.Equals(primary.Host, host, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(secondary.Host, host, StringComparison.OrdinalIgnoreCase);
                if (!knownHost)
                    return;

                DateTime now = DateTime.UtcNow;
                if (firstControlResultUtc == DateTime.MinValue)
                    firstControlResultUtc = now;

                ProbeTargetState target = string.Equals(primary.Host, host, StringComparison.OrdinalIgnoreCase)
                    ? primary : secondary;
                if ((status == IPStatus.Success && rttMs >= 0) || status == IPStatus.TimedOut)
                {
                    target.LastControlOutcomeUtc = now;
                    target.LastControlSucceeded = status == IPStatus.Success;
                }

                if (status == IPStatus.Success && rttMs >= 0)
                {
                    lastControlSuccessUtc = now;
                    // PingReply.RoundtripTime is an integer and may round to 0.
                    lastControlRttMs = Math.Max(1, rttMs);
                    RecordControlOutcome_NoLock(true);
                }
                else if (status == IPStatus.TimedOut)
                {
                    lastControlTimeoutUtc = now;
                    controlTimeoutCount++;
                    RecordControlOutcome_NoLock(false);
                }

                // Completion data is carried by the normal FastPing publish tick.
                // Never add extra UI/analyzer ticks for control probe results.
                RecomputeState_NoLock();
            }
        }

        private void RecordControlOutcome_NoLock(bool success)
        {
            controlOutcomes[controlOutcomeIndex] = success ? (byte)1 : (byte)0;
            controlOutcomeIndex = (controlOutcomeIndex + 1) % controlOutcomes.Length;
            if (controlOutcomeCount < controlOutcomes.Length)
                controlOutcomeCount++;
        }

        private double ComputeControlLoss_NoLock()
        {
            if (controlOutcomeCount == 0)
                return -1; // no observed control ICMP results yet

            double misses = 0;
            double total = 0;
            for (int age = 0; age < controlOutcomeCount; age++)
            {
                int idx = (controlOutcomeIndex - 1 - age + controlOutcomes.Length) % controlOutcomes.Length;
                double weight = age < 3 ? 0.90 : age < 7 ? 0.65 : age < 12 ? 0.40 : 0.20;
                total += weight;
                if (controlOutcomes[idx] == 0)
                    misses += weight;
            }
            return total > 0 ? misses / total : -1;
        }

        private async Task RunProbeLoop()
        {
            while (running)
            {
                try
                {
                    ProbeTargetState target = null;
                    Ping ping = null;

                    lock (sync)
                    {
                        DateTime now = DateTime.UtcNow;
                        bool primaryDue =
                            !string.IsNullOrWhiteSpace(primary.Host) &&
                            !IsBackoffActive_NoLock(primary) &&
                            (lastPrimaryProbeUtc == DateTime.MinValue ||
                             (now - lastPrimaryProbeUtc).TotalMilliseconds >= GetPerTargetPeriodMs());

                        bool secondaryDue =
                            !string.IsNullOrWhiteSpace(secondary.Host) &&
                            !IsBackoffActive_NoLock(secondary) &&
                            (lastSecondaryProbeUtc == DateTime.MinValue ||
                             (now - lastSecondaryProbeUtc).TotalMilliseconds >= GetPerTargetPeriodMs());

                        if (primaryDue && secondaryDue)
                        {
                            double primaryAge = lastPrimaryProbeUtc == DateTime.MinValue
                                ? double.MaxValue
                                : (now - lastPrimaryProbeUtc).TotalMilliseconds;

                            double secondaryAge = lastSecondaryProbeUtc == DateTime.MinValue
                                ? double.MaxValue
                                : (now - lastSecondaryProbeUtc).TotalMilliseconds;

                            if (primaryAge >= secondaryAge)
                            {
                                target = primary;
                                ping = pingPrimary;
                                lastPrimaryProbeUtc = now;
                            }
                            else
                            {
                                target = secondary;
                                ping = pingSecondary;
                                lastSecondaryProbeUtc = now;
                            }
                        }
                        else if (primaryDue)
                        {
                            target = primary;
                            ping = pingPrimary;
                            lastPrimaryProbeUtc = now;
                        }
                        else if (secondaryDue)
                        {
                            target = secondary;
                            ping = pingSecondary;
                            lastSecondaryProbeUtc = now;
                        }
                    }

                    if (target != null && !string.IsNullOrWhiteSpace(target.Host))
                        await ProbeAsync(target, ping);

                    await Task.Delay(GetProbeIntervalMs());
                }
                catch (Exception ex)
                {
                    if (running)
                        Logger.Log("fastping", "loop error: " + ex.Message);

                    await Task.Delay(250);
                }
            }
        }

        private async Task RunPublishLoop()
        {
            while (running)
            {
                FastPingState snapshot = null;

                try
                {
                    lock (sync)
                    {
                        RecomputeState_NoLock();
                        snapshot = state.Clone();
                    }

                    try
                    {
                        StateUpdated?.Invoke(snapshot);
                    }
                    catch
                    {
                    }

                    await Task.Delay(PublishIntervalMs);
                }
                catch (Exception ex)
                {
                    if (running)
                        Logger.Log("fastping", "publish loop error: " + ex.Message);

                    await Task.Delay(250);
                }
            }
        }

        private async Task ProbeAsync(ProbeTargetState target, Ping ping)
        {
            string host;
            int timeoutMs;

            lock (sync)
            {
                host = target.Host;
                timeoutMs = ComputeProbeTimeout_NoLock();
                target.LastProbeUtc = DateTime.UtcNow;
            }

            // Capture completion before acquiring the state lock: lock contention
            // must not be mistaken for time spent awaiting an ICMP response.
            DateTime requestStartUtc = DateTime.UtcNow;
            long requestStartTicks = Stopwatch.GetTimestamp();
            try
            {
                PingReply reply = await ping.SendPingAsync(host, timeoutMs, Payload);
                long requestEndTicks = Stopwatch.GetTimestamp();
                DateTime requestEndUtc = DateTime.UtcNow;
                string timing = FormatProbeTiming(requestStartUtc, requestEndUtc,
                    requestStartTicks, requestEndTicks, timeoutMs, false);

                lock (sync)
                {
                    if (reply.Status == IPStatus.Success)
                    {
                        Logger.LogFastPingRaw(reply.RoundtripTime + "ms | " + host + timing);
                        RegisterSuccess_NoLock(target, reply.RoundtripTime);
                        RecordEvaluationSample_NoLock(
                            target.Name,
                            host,
                            reply.RoundtripTime,
                            true,
                            false,
                            false,
                            false);
                    }
                    else
                    {
                        bool isTimeout = reply.Status == IPStatus.TimedOut;

                        Logger.LogFastPingRaw("FAIL(" + reply.Status + ") | " + host + timing);
                        RegisterMiss_NoLock(target, isTimeout);
                        RecordEvaluationSample_NoLock(
                            target.Name,
                            host,
                            -1,
                            false,
                            isTimeout,
                            !isTimeout,
                            false);
                    }

                    RecomputeState_NoLock();
                }
            }
            catch (Exception ex)
            {
                long requestEndTicks = Stopwatch.GetTimestamp();
                DateTime requestEndUtc = DateTime.UtcNow;
                string timing = FormatProbeTiming(requestStartUtc, requestEndUtc,
                    requestStartTicks, requestEndTicks, timeoutMs, false);
                lock (sync)
                {
                    Logger.LogFastPingRaw("EXC(" + ex.GetType().Name + ": " + ex.Message + ") | " + host + timing);
                    RegisterMiss_NoLock(target);
                    RecordEvaluationSample_NoLock(
                        target.Name,
                        host,
                        -1,
                        false,
                        false,
                        true,
                        false);
                    RecomputeState_NoLock();
                }
            }
            await MaybeRunEvaluationBurstAsync(target, ping);
        }

        // The original raw-log prefix remains unchanged for existing parsers.
        // Stopwatch elapsed time is monotonic; UTC fields align with the control CSV.
        private static string FormatProbeTiming(
            DateTime startedUtc, DateTime completedUtc,
            long startedTicks, long completedTicks, int configuredTimeoutMs, bool burst)
        {
            double elapsedMs = (completedTicks - startedTicks) * 1000.0 / Stopwatch.Frequency;
            return " | start_utc=" + startedUtc.ToString("o", CultureInfo.InvariantCulture) +
                   " | end_utc=" + completedUtc.ToString("o", CultureInfo.InvariantCulture) +
                   " | elapsed_ms=" + elapsedMs.ToString("0.000", CultureInfo.InvariantCulture) +
                   " | timeout_ms=" + configuredTimeoutMs.ToString(CultureInfo.InvariantCulture) +
                   " | burst=" + (burst ? "1" : "0");
        }

        private async Task MaybeRunEvaluationBurstAsync(ProbeTargetState target, Ping ping)
        {
            string host = null;
            bool shouldRun = false;

            lock (sync)
            {
                if (!evaluationWindowActive)
                    return;

                if (IsEvaluationWarmupActive_NoLock())
                    return;

                if (target == null || string.IsNullOrWhiteSpace(target.Host))
                    return;

                DateTime now = DateTime.UtcNow;

                if (lastEvaluationBurstUtc != DateTime.MinValue &&
                    (now - lastEvaluationBurstUtc).TotalMilliseconds < EvaluationBurstIntervalMs)
                    return;

                lastEvaluationBurstUtc = now;
                host = target.Host;
                shouldRun = true;
            }

            if (!shouldRun)
                return;

            Logger.Log("fastping", "evaluation burst -> " + host);

            for (int i = 0; i < EvaluationBurstExtraProbes; i++)
            {
                int timeoutMs = 0;
                DateTime requestStartUtc = DateTime.MinValue;
                long requestStartTicks = 0;
                try
                {
                    await Task.Delay(EvaluationBurstProbeDelayMs);

                    lock (sync)
                    {
                        timeoutMs = ComputeProbeTimeout_NoLock();
                    }

                    requestStartUtc = DateTime.UtcNow;
                    requestStartTicks = Stopwatch.GetTimestamp();
                    PingReply reply = await ping.SendPingAsync(host, timeoutMs, Payload);
                    long requestEndTicks = Stopwatch.GetTimestamp();
                    DateTime requestEndUtc = DateTime.UtcNow;
                    string timing = FormatProbeTiming(requestStartUtc, requestEndUtc,
                        requestStartTicks, requestEndTicks, timeoutMs, true);

                    lock (sync)
                    {
                        if (reply.Status == IPStatus.Success)
                        {
                            Logger.LogFastPingRaw(reply.RoundtripTime + "ms | " + host + " [burst]" + timing);
                            RegisterSuccess_NoLock(target, reply.RoundtripTime);
                            RecordEvaluationSample_NoLock(
                                target.Name,
                                host,
                                reply.RoundtripTime,
                                true,
                                false,
                                false,
                                true);
                        }
                        else
                        {
                            bool isTimeout = reply.Status == IPStatus.TimedOut;

                            Logger.LogFastPingRaw("FAIL(" + reply.Status + ") | " + host + timing);
                            RegisterMiss_NoLock(target, isTimeout);
                            RecordEvaluationSample_NoLock(
                                target.Name,
                                host,
                                -1,
                                false,
                                isTimeout,
                                !isTimeout,
                                false);
                        }

                        RecomputeState_NoLock();
                    }
                }
                catch (Exception ex)
                {
                    // An exception before SendPingAsync is not a completed probe.
                    string timing = requestStartTicks == 0 ? " | request_not_started=1" :
                        FormatProbeTiming(requestStartUtc, DateTime.UtcNow,
                            requestStartTicks, Stopwatch.GetTimestamp(), timeoutMs, true);
                    lock (sync)
                    {
                        Logger.LogFastPingRaw("EXC(" + ex.GetType().Name + ": " + ex.Message + ") | " + host + " [burst]" + timing);
                        RegisterMiss_NoLock(target);
                        RecordEvaluationSample_NoLock(
                            target.Name,
                            host,
                            -1,
                            false,
                            false,
                            true,
                            true);
                        RecomputeState_NoLock();
                    }
                }
            }
        }

        private void RecordEvaluationSample_NoLock(
            string probeName,
            string host,
            double rttMs,
            bool success,
            bool timeout,
            bool exception,
            bool burst)
        {
            if (!evaluationWindowActive)
                return;

            DateTime now = DateTime.UtcNow;

            EvaluationSample sample = new EvaluationSample
            {
                TimeUtc = now,
                ProbeName = probeName,
                Host = host,
                RttMs = rttMs,
                Success = success,
                Timeout = timeout,
                Exception = exception,
                Burst = burst
            };

            evaluationSamples[evaluationSampleIndex] = sample;
            evaluationSampleIndex = (evaluationSampleIndex + 1) % evaluationSamples.Length;

            if (evaluationSampleCount < evaluationSamples.Length)
                evaluationSampleCount++;
        }

        private EvaluationStats BuildEvaluationStats_NoLock()
        {
            EvaluationStats stats = new EvaluationStats();

            if (evaluationSampleCount == 0)
                return stats;

            double[] rtts = new double[evaluationSampleCount];
            int rttCount = 0;

            double jitterSum = 0;
            int jitterPairs = 0;
            double lastRtt = -1;

            for (int i = 0; i < evaluationSampleCount; i++)
            {
                EvaluationSample sample = evaluationSamples[i];
                if (sample == null)
                    continue;

                if (sample.TimeUtc < evaluationWindowEffectiveStartUtc)
                    continue;

                stats.TotalSamples++;

                if (sample.Burst)
                    stats.BurstSampleCount++;

                if (sample.Success && sample.RttMs > 0)
                {
                    stats.SuccessCount++;

                    if (sample.Burst)
                        stats.BurstSuccessCount++;

                    rtts[rttCount++] = sample.RttMs;

                    if (lastRtt > 0)
                    {
                        jitterSum += Math.Abs(sample.RttMs - lastRtt);
                        jitterPairs++;
                    }

                    lastRtt = sample.RttMs;
                }
                else if (sample.Timeout)
                {
                    stats.TimeoutCount++;

                    if (sample.Burst)
                        stats.BurstTimeoutCount++;
                }
                else if (sample.Exception)
                {
                    stats.ExceptionCount++;

                    if (sample.Burst)
                        stats.BurstExceptionCount++;
                }
            }

            if (stats.TotalSamples <= 0)
                return stats;

            stats.TimeoutRate = (double)stats.TimeoutCount / stats.TotalSamples;
            stats.ExceptionRate = (double)stats.ExceptionCount / stats.TotalSamples;
            stats.SuccessRate = (double)stats.SuccessCount / stats.TotalSamples;

            if (stats.BurstSampleCount > 0)
            {
                stats.BurstSuccessRate = (double)stats.BurstSuccessCount / stats.BurstSampleCount;
                stats.BurstTimeoutRate = (double)stats.BurstTimeoutCount / stats.BurstSampleCount;
                stats.BurstExceptionRate = (double)stats.BurstExceptionCount / stats.BurstSampleCount;
            }

            if (rttCount > 0)
            {
                Array.Sort(rtts, 0, rttCount);

                stats.MedianMs = PercentileSorted(rtts, rttCount, 0.50);
                stats.P90Ms = PercentileSorted(rtts, rttCount, 0.90);
                stats.P95Ms = PercentileSorted(rtts, rttCount, 0.95);
                stats.MaxMs = rtts[rttCount - 1];
                stats.MinMs = rtts[0];
                stats.JitterMs = jitterPairs > 0 ? jitterSum / jitterPairs : 0;
            }

            stats.IsValid =
                stats.TotalSamples >= 16 &&
                stats.SuccessCount >= 10 &&
                stats.ExceptionCount <= 3 &&
                stats.TimeoutRate <= 0.35;

            return stats;
        }

        private static double PercentileSorted(double[] values, int count, double percentile)
        {
            if (values == null || count <= 0)
                return -1;

            if (count == 1)
                return values[0];

            double rawIndex = (count - 1) * percentile;
            int low = (int)Math.Floor(rawIndex);
            int high = (int)Math.Ceiling(rawIndex);

            if (low == high)
                return values[low];

            double fraction = rawIndex - low;
            return values[low] + (values[high] - values[low]) * fraction;
        }

        private static string FormatEvalDouble(double value)
        {
            if (value < 0)
                return "--";

            return ((int)Math.Round(value)).ToString();
        }

        private int GetProbeIntervalMs()
        {
            return evaluationMode ? EvaluationProbeIntervalMs : NormalProbeIntervalMs;
        }

        private int GetPerTargetPeriodMs()
        {
            return evaluationMode ? EvaluationPerTargetPeriodMs : NormalPerTargetPeriodMs;
        }

        private int GetBaseProbeTimeoutMs()
        {
            return evaluationMode ? EvaluationBaseProbeTimeoutMs : NormalBaseProbeTimeoutMs;
        }

        private int GetMaxProbeTimeoutMs()
        {
            return evaluationMode ? EvaluationMaxProbeTimeoutMs : NormalMaxProbeTimeoutMs;
        }

        private int GetStaleAfterMs()
        {
            return evaluationMode ? EvaluationStaleAfterMs : NormalStaleAfterMs;
        }

        private int GetMissesBeforeDegrade()
        {
            return evaluationMode ? EvaluationMissesBeforeDegrade : NormalMissesBeforeDegrade;
        }

        private static bool IsBackoffActive_NoLock(ProbeTargetState target)
        {
            return target != null &&
                   target.MissBackoffUntilUtc != DateTime.MinValue &&
                   DateTime.UtcNow < target.MissBackoffUntilUtc;
        }

        private bool IsEvaluationWarmupActive_NoLock()
        {
            if (!evaluationMode)
                return false;

            if (evaluationModeSinceUtc == DateTime.MinValue)
                return false;

            return (DateTime.UtcNow - evaluationModeSinceUtc).TotalMilliseconds < EvaluationWarmupMs;
        }

        private int ComputeProbeTimeout_NoLock()
        {
            double basis = tunnelLatencyMs > 0 ? tunnelLatencyMs : state.StablePingMs;

            if (basis <= 0)
                return GetBaseProbeTimeoutMs();

            // More forgiving for LTE / transient radio delay
            int timeout = (int)Math.Round(basis * 4.4 + 220.0);

            if (state.JitterMs > 0)
                timeout += (int)Math.Round(Math.Min(350.0, state.JitterMs * 6.0));

            if (state.LossRate > 0.18)
                timeout += 180;

            if (state.BadQualityRate > 0.20)
                timeout += 120;

            if (timeout < GetBaseProbeTimeoutMs())
                timeout = GetBaseProbeTimeoutMs();

            if (timeout > GetMaxProbeTimeoutMs())
                timeout = GetMaxProbeTimeoutMs();

            return timeout;
        }

        private void RegisterSuccess_NoLock(ProbeTargetState target, long rttMsRaw)
        {
            double sample = rttMsRaw < 0 ? 0 : rttMsRaw;
            DateTime now = DateTime.UtcNow;

            target.LastSuccessUtc = now;
            target.ConsecutiveMisses = 0;
            target.MissBackoffUntilUtc = DateTime.MinValue;
            target.LastSampleMs = sample;

            PushOutcome_NoLock(target, true);
            PushSuccessRtt_NoLock(target, sample);

            target.InstantPingMs = ComputeInstant_NoLock(target);
            target.FloorPingMs = ComputeFloor_NoLock(target);

            if (target.StablePingMs <= 0)
            {
                target.StablePingMs = sample;
            }
            else
            {
                bool hugeSpike =
                    sample > target.StablePingMs * 2.2 &&
                    sample - target.StablePingMs > 35.0;

                double alpha = hugeSpike ? HugeSpikeStableAlpha : StableAlpha;
                target.StablePingMs = target.StablePingMs + alpha * (sample - target.StablePingMs);
            }

            UpdateJitter_NoLock(target, sample);

            target.LossRate = ComputeLossRate_NoLock(target);

            UpdateBaseline_NoLock(target);
            UpdateBadQualityRate_NoLock(target);

            target.Confidence = ComputeConfidence_NoLock(target);
        }

        private void RegisterMiss_NoLock(ProbeTargetState target, bool isTimeout = false)
        {
            target.ConsecutiveMisses++;
            target.LastMissWasTimeout = isTimeout;
            PushOutcome_NoLock(target, false);

            int backoffMs = 0;

            if (target.ConsecutiveMisses >= 6)
                backoffMs = evaluationMode ? 2000 : 1300;
            else if (target.ConsecutiveMisses == 5)
                backoffMs = evaluationMode ? 1450 : 950;
            else if (target.ConsecutiveMisses == 4)
                backoffMs = evaluationMode ? 1000 : 650;

            if (backoffMs > 0)
                target.MissBackoffUntilUtc = DateTime.UtcNow.AddMilliseconds(backoffMs);

            target.LossRate = ComputeLossRate_NoLock(target);
            UpdateBadQualityRate_NoLock(target);
            target.Confidence = ComputeConfidence_NoLock(target);
        }

        private void UpdateJitter_NoLock(ProbeTargetState target, double sample)
        {
            if (target.StablePingMs <= 0)
            {
                target.JitterMs = 0;
                return;
            }

            double deviation = Math.Abs(sample - target.StablePingMs);

            if (target.JitterMs <= 0)
                target.JitterMs = deviation;
            else
                target.JitterMs = target.JitterMs + JitterAlpha * (deviation - target.JitterMs);
        }

        private void UpdateBaseline_NoLock(ProbeTargetState target)
        {
            if (target.StablePingMs <= 0)
                return;

            if (target.BaselinePingMs <= 0)
            {
                target.BaselinePingMs = target.StablePingMs;
                return;
            }

            bool goodWindow =
                target.LossRate <= BaselineGoodLossRate &&
                target.JitterMs >= 0 && target.JitterMs <= BaselineGoodJitterMs &&
                target.InstantPingMs > 0 &&
                target.BaselinePingMs > 0 &&
                target.InstantPingMs <= target.BaselinePingMs + BaselineGoodInstantDeltaMs &&
                target.ConsecutiveMisses == 0;

            if (goodWindow)
            {
                target.BaselinePingMs =
                    target.BaselinePingMs + BaselineAlpha * (target.StablePingMs - target.BaselinePingMs);
            }
            else
            {
                if (target.StablePingMs < target.BaselinePingMs)
                {
                    target.BaselinePingMs =
                        target.BaselinePingMs + (BaselineAlpha * 0.5) * (target.StablePingMs - target.BaselinePingMs);
                }
                else
                {
                    target.BaselinePingMs =
                        target.BaselinePingMs + 0.01 * (target.StablePingMs - target.BaselinePingMs);
                }
            }
        }

        private void UpdateBadQualityRate_NoLock(ProbeTargetState target)
        {
            if (target == null)
            {
                return;
            }

            double reference = target.BaselinePingMs > 0 ? target.BaselinePingMs : target.StablePingMs;
            if (reference <= 0)
            {
                target.BadQualityRate = 0;
                return;
            }

            double weightedBad = 0.0;
            double weightedTotal = 0.0;

            // weigh recent successful RTTs more
            for (int age = 0; age < target.SuccessCount; age++)
            {
                int idx = (target.SuccessIndex - 1 - age + target.SuccessRtts.Length) % target.SuccessRtts.Length;
                double value = target.SuccessRtts[idx];
                if (value <= 0)
                    continue;

                double weight;
                if (age < 3) weight = 0.90;
                else if (age < 6) weight = 0.65;
                else if (age < 9) weight = 0.40;
                else weight = 0.20;

                bool badSuccess =
                    value > reference + 30.0 ||
                    value > reference * 1.55;

                weightedTotal += weight;
                if (badSuccess)
                    weightedBad += weight;
            }

            // Successful bad RTTs are real impairment even when early misses are expected.
            target.SuccessfulBadQualityRate = weightedTotal > 0 ? weightedBad / weightedTotal : 0;

            // misses count, but not as brutally as before
            for (int age = 0; age < target.OutcomeCount; age++)
            {
                int idx = (target.OutcomeIndex - 1 - age + target.Outcomes.Length) % target.Outcomes.Length;
                byte outcome = target.Outcomes[idx];

                if (outcome != 0)
                    continue;

                double weight;
                if (age < 4) weight = 0.55;
                else if (age < 8) weight = 0.40;
                else if (age < 12) weight = 0.22;
                else weight = 0.10;

                weightedTotal += weight;
                weightedBad += weight;
            }

            target.BadQualityRate = weightedTotal > 0
                ? weightedBad / weightedTotal
                : 0.0;
        }

        private void PushSuccessRtt_NoLock(ProbeTargetState target, double sample)
        {
            target.SuccessRtts[target.SuccessIndex] = sample;
            target.SuccessTimes[target.SuccessIndex] = DateTime.UtcNow;
            target.SuccessIndex = (target.SuccessIndex + 1) % target.SuccessRtts.Length;

            if (target.SuccessCount < target.SuccessRtts.Length)
                target.SuccessCount++;
        }

        private void PushOutcome_NoLock(ProbeTargetState target, bool success)
        {
            target.Outcomes[target.OutcomeIndex] = success ? (byte)1 : (byte)0;
            target.OutcomeIndex = (target.OutcomeIndex + 1) % target.Outcomes.Length;

            if (target.OutcomeCount < target.Outcomes.Length)
                target.OutcomeCount++;
        }

        private double ComputeInstant_NoLock(ProbeTargetState target)
        {
            if (target.SuccessCount == 0)
                return -1;

            int idx = (target.SuccessIndex - 1 + target.SuccessRtts.Length) % target.SuccessRtts.Length;
            double value = target.SuccessRtts[idx];

            return value > 0 ? value : -1;
        }

        private double ComputeFloor_NoLock(ProbeTargetState target)
        {
            if (target.SuccessCount == 0)
                return -1;

            DateTime cutoff = DateTime.UtcNow.AddSeconds(-8);
            double best = double.MaxValue;

            for (int i = 0; i < target.SuccessCount; i++)
            {
                double value = target.SuccessRtts[i];
                DateTime when = target.SuccessTimes[i];

                if (value <= 0 || when < cutoff)
                    continue;

                if (value < best)
                    best = value;
            }

            if (best != double.MaxValue)
                return best;

            for (int i = 0; i < target.SuccessCount; i++)
            {
                double value = target.SuccessRtts[i];
                if (value > 0 && value < best)
                    best = value;
            }

            return best == double.MaxValue ? -1 : best;
        }

        private double ComputeLossRate_NoLock(ProbeTargetState target)
        {
            if (target == null || target.OutcomeCount == 0)
                return 0;

            double weightedMisses = 0.0;
            double weightedTotal = 0.0;

            // newest samples should matter more than old ones
            for (int age = 0; age < target.OutcomeCount; age++)
            {
                int idx = (target.OutcomeIndex - 1 - age + target.Outcomes.Length) % target.Outcomes.Length;
                byte outcome = target.Outcomes[idx];

                double weight;
                if (age < 3) weight = 0.90;
                else if (age < 7) weight = 0.65;
                else if (age < 12) weight = 0.40;
                else weight = 0.20;

                weightedTotal += weight;

                if (outcome == 0)
                    weightedMisses += weight;
            }

            if (weightedTotal <= 0.0)
                return 0.0;

            return weightedMisses / weightedTotal;
        }

        private double ComputeConfidence_NoLock(ProbeTargetState target)
        {
            double confidence = 1.0;

            if (target.LastSuccessUtc == DateTime.MinValue)
                return 0.0;

            double ageMs = (DateTime.UtcNow - target.LastSuccessUtc).TotalMilliseconds;
            if (ageMs > 700) confidence -= 0.03;
            if (ageMs > 1300) confidence -= 0.05;
            if (ageMs > 2200) confidence -= 0.08;
            if (ageMs > GetStaleAfterMs()) confidence -= 0.18;

            confidence -= target.LossRate * 0.22;
            confidence -= target.BadQualityRate * 0.12;

            if (target.JitterMs > 10.0)
                confidence -= 0.04;
            if (target.JitterMs > 16.0)
                confidence -= 0.06;
            if (target.JitterMs > 24.0)
                confidence -= 0.08;

            if (target.ConsecutiveMisses >= GetMissesBeforeDegrade())
                confidence -= 0.20;
            else if (target.ConsecutiveMisses == 4)
                confidence -= 0.08;
            else if (target.ConsecutiveMisses == 3)
                confidence -= 0.04;

            if (confidence < 0)
                confidence = 0;
            if (confidence > 1)
                confidence = 1;

            return confidence;
        }

        private void RecomputeState_NoLock()
        {
            FastPingState next = new FastPingState();

            next.IsEvaluationMode = evaluationMode;
            next.LastControlTimeoutUtc = lastControlTimeoutUtc;
            next.ControlTimeoutCount = controlTimeoutCount;
            next.ControlHasResults = firstControlResultUtc != DateTime.MinValue;
            next.ControlLastSuccessUtc = lastControlSuccessUtc;
            next.ControlRttMs = lastControlRttMs;
            next.ControlLossRate = ComputeControlLoss_NoLock();
            DateTime controlFreshnessStart = lastControlSuccessUtc != DateTime.MinValue
                ? lastControlSuccessUtc : firstControlResultUtc;
            next.ControlIsStale = next.ControlHasResults &&
                (DateTime.UtcNow - controlFreshnessStart).TotalMilliseconds > GetStaleAfterMs();

            next.PrimaryTarget = primary.Host;
            next.SecondaryTarget = secondary.Host;

            next.PrimaryInstantMs = primary.InstantPingMs;
            next.PrimaryStableMs = primary.StablePingMs;
            next.PrimaryFloorMs = primary.FloorPingMs;
            next.PrimaryBaselineMs = primary.BaselinePingMs;
            next.PrimaryJitterMs = primary.JitterMs;
            next.PrimaryLossRate = primary.LossRate;
            next.PrimaryBadQualityRate = primary.BadQualityRate;
            next.PrimaryConfidence = primary.Confidence;

            next.SecondaryInstantMs = secondary.InstantPingMs;
            next.SecondaryStableMs = secondary.StablePingMs;
            next.SecondaryFloorMs = secondary.FloorPingMs;
            next.SecondaryBaselineMs = secondary.BaselinePingMs;
            next.SecondaryJitterMs = secondary.JitterMs;
            next.SecondaryLossRate = secondary.LossRate;
            next.SecondaryBadQualityRate = secondary.BadQualityRate;
            next.SecondaryConfidence = secondary.Confidence;

            next.TunnelLatencyMs = tunnelLatencyMs;

            bool primaryFresh = IsFresh_NoLock(primary);
            bool secondaryFresh = IsFresh_NoLock(secondary);

            double bestStableProbe = ChooseBestStableProbe_NoLock(primaryFresh, secondaryFresh);
            double bestFloorProbe = ChooseBestFloorProbe_NoLock(primaryFresh, secondaryFresh);
            double bestBaselineProbe = ChooseBestBaselineProbe_NoLock(primaryFresh, secondaryFresh);
            double bestJitterProbe = ChooseBestJitterProbe_NoLock(primaryFresh, secondaryFresh);

            next.StablePingMs = bestStableProbe;
            next.FloorPingMs = bestFloorProbe;
            next.BaselinePingMs = bestBaselineProbe;
            next.JitterMs = bestJitterProbe;

            // Keep the existing stable/jitter/loss aggregates for the adaptive
            // timeout, route evaluation and raw telemetry. The live measurement
            // is a separate, unsmoothed FastPing reply with its own references.
            bool primaryValid = primaryFresh && primary.ConsecutiveMisses == 0;
            bool secondaryValid = secondaryFresh && secondary.ConsecutiveMisses == 0;
            ProbeTargetState selected = null;
            if (primaryValid && secondaryValid)
                selected = primary.LastSampleMs >= secondary.LastSampleMs ? primary : secondary;
            else if (primaryValid)
                selected = primary;
            else if (secondaryValid)
                selected = secondary;
            else if (primary.LastSuccessUtc != DateTime.MinValue || secondary.LastSuccessUtc != DateTime.MinValue)
                selected = primary.LastSuccessUtc >= secondary.LastSuccessUtc ? primary : secondary;

            next.MeasurementHeld = selected != null && !primaryValid && !secondaryValid;
            next.MeasurementTarget = selected != null ? selected.Host : null;
            next.InstantPingMs = selected != null ? Math.Max(1, selected.LastSampleMs) : -1;
            next.MeasurementBaselineMs = selected != null ? selected.BaselinePingMs : -1;
            next.MeasurementFloorMs = selected != null ? selected.FloorPingMs : -1;
            next.MeasurementJitterMs = selected != null ? selected.JitterMs : -1;
            next.MeasurementBadQualityRate = Math.Max(
                primaryValid ? primary.SuccessfulBadQualityRate : 0,
                secondaryValid ? secondary.SuccessfulBadQualityRate : 0);
            next.SpikeDetected = !next.MeasurementHeld && !IsEvaluationWarmupActive_NoLock() &&
                ((primaryValid && IsSpike_NoLock(Math.Max(1, primary.LastSampleMs), primary.StablePingMs, primary.FloorPingMs)) ||
                 (secondaryValid && IsSpike_NoLock(Math.Max(1, secondary.LastSampleMs), secondary.StablePingMs, secondary.FloorPingMs)));

            next.PrimaryMissStatus = ClassifyMiss_NoLock(primary);
            next.SecondaryMissStatus = ClassifyMiss_NoLock(secondary);
            next.MeasurementStale = !primaryFresh && !secondaryFresh &&
                next.PrimaryMissStatus != FastPingMissStatus.Expected &&
                next.SecondaryMissStatus != FastPingMissStatus.Expected;
            next.PrimaryLastSampleMs = primary.LastSampleMs;
            next.SecondaryLastSampleMs = secondary.LastSampleMs;

            next.LossRate = ComputeCombinedLoss_NoLock(primaryFresh, secondaryFresh);
            next.BadQualityRate = ComputeCombinedBadQuality_NoLock(primaryFresh, secondaryFresh);
            next.Confidence = ComputeCombinedConfidence_NoLock(primaryFresh, secondaryFresh);

            next.IsStale = !primaryFresh && !secondaryFresh;
            next.PrimaryFresh = primaryFresh;
            next.SecondaryFresh = secondaryFresh;

            next.PrimarySecondaryDivergenceMs = ComputeDivergence_NoLock(primaryFresh, secondaryFresh);

            next.DisplayedPingMs = next.InstantPingMs;
            next.OffBaseline = ComputeOffBaseline_NoLock(next);
            next.HealthState = ComputeHealthState_NoLock(next);

            if (next.PrimaryMissStatus != state.PrimaryMissStatus ||
                next.SecondaryMissStatus != state.SecondaryMissStatus)
                Logger.Log("fastping", "miss interpretation | primary=" + next.PrimaryMissStatus +
                    " | secondary=" + next.SecondaryMissStatus + " | not game UDP loss");

            state = next;
        }

        private bool IsSpike_NoLock(double instant, double stable, double floor)
        {
            if (instant <= 0)
                return false;

            if (stable > 0)
            {
                if (instant - stable >= SpikeDeltaMs)
                    return true;

                if (instant > stable * RelativeSpikeMultiplier)
                    return true;
            }

            if (floor > 0 && instant - floor >= FloorSpikeDeltaMs)
                return true;

            return false;
        }

        private bool ComputeOffBaseline_NoLock(FastPingState s)
        {
            return !IsEvaluationWarmupActive_NoLock() && !s.MeasurementHeld &&
                ((s.MeasurementBaselineMs > 0 && s.InstantPingMs > s.MeasurementBaselineMs + 12.0) ||
                 s.MeasurementJitterMs > 10.0 || s.SpikeDetected);
        }

        private FastPingHealthState ComputeHealthState_NoLock(FastPingState s)
        {
            if (s.BothMissesCorroborated)
                return FastPingHealthState.Critical;
            if (s.HasCorroboratedMiss)
                return FastPingHealthState.Warning;
            if (s.MeasurementStale)
                return FastPingHealthState.Stale;
            if (s.MeasurementHeld || IsEvaluationWarmupActive_NoLock())
                return FastPingHealthState.Healthy;
            if (s.InstantPingMs >= 180 || s.MeasurementJitterMs >= 50)
                return FastPingHealthState.Critical;
            if (s.InstantPingMs >= 110 || s.MeasurementJitterMs >= 20 ||
                s.MeasurementBadQualityRate >= 0.44 ||
                (s.MeasurementBaselineMs > 0 && s.InstantPingMs > s.MeasurementBaselineMs + 40))
                return FastPingHealthState.Warning;
            return s.OffBaseline ? FastPingHealthState.OffBaseline : FastPingHealthState.Healthy;
        }

        private bool IsFresh_NoLock(ProbeTargetState target)
        {
            if (target.LastSuccessUtc == DateTime.MinValue)
                return false;

            return (DateTime.UtcNow - target.LastSuccessUtc).TotalMilliseconds <= GetStaleAfterMs();
        }

        private double ChooseBestStableProbe_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (primaryFresh && secondaryFresh)
            {
                return primary.Confidence >= secondary.Confidence
                    ? primary.StablePingMs
                    : secondary.StablePingMs;
            }

            if (primaryFresh)
                return primary.StablePingMs;

            if (secondaryFresh)
                return secondary.StablePingMs;

            if (primary.StablePingMs > 0)
                return primary.StablePingMs;

            return secondary.StablePingMs;
        }

        private double ChooseBestFloorProbe_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (primaryFresh && secondaryFresh)
            {
                if (primary.FloorPingMs > 0 && secondary.FloorPingMs > 0)
                    return Math.Min(primary.FloorPingMs, secondary.FloorPingMs);

                if (primary.FloorPingMs > 0)
                    return primary.FloorPingMs;

                return secondary.FloorPingMs;
            }

            if (primaryFresh)
                return primary.FloorPingMs;

            if (secondaryFresh)
                return secondary.FloorPingMs;

            if (primary.FloorPingMs > 0)
                return primary.FloorPingMs;

            return secondary.FloorPingMs;
        }

        private double ChooseBestBaselineProbe_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (primaryFresh && secondaryFresh)
            {
                if (primary.BaselinePingMs > 0 && secondary.BaselinePingMs > 0)
                    return Math.Min(primary.BaselinePingMs, secondary.BaselinePingMs);

                if (primary.BaselinePingMs > 0)
                    return primary.BaselinePingMs;

                return secondary.BaselinePingMs;
            }

            if (primaryFresh)
                return primary.BaselinePingMs;

            if (secondaryFresh)
                return secondary.BaselinePingMs;

            if (primary.BaselinePingMs > 0)
                return primary.BaselinePingMs;

            return secondary.BaselinePingMs;
        }

        private double ChooseBestJitterProbe_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (primaryFresh && secondaryFresh)
            {
                if (primary.Confidence >= secondary.Confidence)
                    return primary.JitterMs;

                return secondary.JitterMs;
            }

            if (primaryFresh)
                return primary.JitterMs;

            if (secondaryFresh)
                return secondary.JitterMs;

            if (primary.JitterMs > 0)
                return primary.JitterMs;

            return secondary.JitterMs;
        }

        private double ComputeDivergence_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (!primaryFresh || !secondaryFresh)
                return 0;

            if (primary.StablePingMs <= 0 || secondary.StablePingMs <= 0)
                return 0;

            return Math.Abs(primary.StablePingMs - secondary.StablePingMs);
        }

        private double ComputeCombinedLoss_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            double explainedMultiplier = GetExplainedMissPenaltyMultiplier_NoLock(primaryFresh, secondaryFresh);

            if (primaryFresh && secondaryFresh)
                return Math.Min(1.0, ((primary.LossRate * 0.55) + (secondary.LossRate * 0.45)) * explainedMultiplier);

            if (primaryFresh)
                return Math.Min(1.0, primary.LossRate * explainedMultiplier);

            if (secondaryFresh)
                return Math.Min(1.0, secondary.LossRate * explainedMultiplier);

            return Math.Min(1.0, ((primary.LossRate + secondary.LossRate) * 0.5) * explainedMultiplier);
        }

        private double ComputeCombinedBadQuality_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            double explainedMultiplier = GetExplainedMissPenaltyMultiplier_NoLock(primaryFresh, secondaryFresh);

            if (primaryFresh && secondaryFresh)
                return Math.Min(1.0, Math.Max(primary.BadQualityRate, secondary.BadQualityRate * 0.90) * explainedMultiplier);

            if (primaryFresh)
                return Math.Min(1.0, primary.BadQualityRate * explainedMultiplier);

            if (secondaryFresh)
                return Math.Min(1.0, secondary.BadQualityRate * explainedMultiplier);

            return Math.Min(1.0, Math.Max(primary.BadQualityRate, secondary.BadQualityRate) * explainedMultiplier);
        }

        private double ComputeCombinedConfidence_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            double explainedMultiplier = GetExplainedMissPenaltyMultiplier_NoLock(primaryFresh, secondaryFresh);

            if (primaryFresh && secondaryFresh)
            {
                double best = Math.Max(primary.Confidence, secondary.Confidence);
                double other = Math.Min(primary.Confidence, secondary.Confidence);

                // still prefer the better path, but don't let one perfect path fully hide a weak other one
                double baseConfidence = (best * 0.75) + (other * 0.25);
                double explainedBoost = (1.0 - explainedMultiplier) * 0.12;
                return Math.Max(0.0, Math.Min(1.0, baseConfidence + explainedBoost));
            }

            if (primaryFresh)
                return Math.Max(0.0, Math.Min(1.0, primary.Confidence + ((1.0 - explainedMultiplier) * 0.08)));

            if (secondaryFresh)
                return Math.Max(0.0, Math.Min(1.0, secondary.Confidence + ((1.0 - explainedMultiplier) * 0.08)));

            return Math.Max(primary.Confidence, secondary.Confidence);
        }

        private double GetExplainedMissPenaltyMultiplier_NoLock(bool primaryFresh, bool secondaryFresh)
        {
            if (IsEvaluationWarmupActive_NoLock())
                return 0.78;

            bool primaryHealthy = primaryFresh && IsTargetHealthyForMissInterpretation_NoLock(primary);
            bool secondaryHealthy = secondaryFresh && IsTargetHealthyForMissInterpretation_NoLock(secondary);

            bool primaryUnstable = primaryFresh && IsTargetUnstableForMissInterpretation_NoLock(primary);
            bool secondaryUnstable = secondaryFresh && IsTargetUnstableForMissInterpretation_NoLock(secondary);

            if (primaryUnstable && secondaryUnstable)
                return 1.0;

            if (primaryUnstable && secondaryHealthy)
                return 0.56;

            if (secondaryUnstable && primaryHealthy)
                return 0.56;

            if ((primaryFresh && !secondaryFresh && primaryHealthy) ||
                (secondaryFresh && !primaryFresh && secondaryHealthy))
                return 0.74;

            return 1.0;
        }

        private static bool IsTargetHealthyForMissInterpretation_NoLock(ProbeTargetState target)
        {
            if (target == null)
                return false;

            return
                target.Confidence >= 0.70 &&
                target.LossRate <= 0.18 &&
                target.BadQualityRate <= 0.30 &&
                target.ConsecutiveMisses <= 2;
        }

        private static bool IsTargetUnstableForMissInterpretation_NoLock(ProbeTargetState target)
        {
            if (target == null)
                return false;

            return
                target.ConsecutiveMisses >= 4 ||
                target.LossRate >= 0.30 ||
                target.BadQualityRate >= 0.42 ||
                target.Confidence < 0.45;
        }

        private FastPingMissStatus ClassifyMiss_NoLock(ProbeTargetState target)
        {
            if (target.ConsecutiveMisses == 0)
                return FastPingMissStatus.None;
            if (!target.LastMissWasTimeout || target.LastControlOutcomeUtc == DateTime.MinValue ||
                target.LastControlOutcomeUtc < target.LastSuccessUtc ||
                (DateTime.UtcNow - target.LastControlOutcomeUtc).TotalMilliseconds > GetStaleAfterMs())
                return FastPingMissStatus.Unverified;
            return target.LastControlSucceeded ? FastPingMissStatus.Expected : FastPingMissStatus.Corroborated;
        }

        private sealed class ProbeTargetState
        {
            public ProbeTargetState(string name)
            {
                Name = name;
            }

            public string Name;
            public string Host;

            public DateTime LastProbeUtc;
            public DateTime LastSuccessUtc;

            public bool LastMissWasTimeout;
            public DateTime LastControlOutcomeUtc;
            public bool LastControlSucceeded;
            public double SuccessfulBadQualityRate;
            public double LastSampleMs = -1;
            public double InstantPingMs = -1;
            public double StablePingMs = -1;
            public double FloorPingMs = -1;
            public double BaselinePingMs = -1;
            public double JitterMs = -1;
            public double LossRate;
            public double BadQualityRate;
            public double Confidence;

            public int ConsecutiveMisses;
            public DateTime MissBackoffUntilUtc = DateTime.MinValue;

            public readonly double[] SuccessRtts = new double[12];
            public readonly DateTime[] SuccessTimes = new DateTime[12];
            public int SuccessIndex;
            public int SuccessCount;

            public readonly byte[] Outcomes = new byte[16];
            public int OutcomeIndex;
            public int OutcomeCount;

            public void Reset(string host)
            {
                Host = host;

                LastProbeUtc = DateTime.MinValue;
                LastSuccessUtc = DateTime.MinValue;

                LastMissWasTimeout = false;
                LastControlOutcomeUtc = DateTime.MinValue;
                LastControlSucceeded = false;
                SuccessfulBadQualityRate = 0;
                LastSampleMs = -1;
                InstantPingMs = -1;
                StablePingMs = -1;
                FloorPingMs = -1;
                BaselinePingMs = -1;
                JitterMs = -1;
                LossRate = 0;
                BadQualityRate = 0;
                Confidence = 0;
                ConsecutiveMisses = 0;
                MissBackoffUntilUtc = DateTime.MinValue;

                Array.Clear(SuccessRtts, 0, SuccessRtts.Length);
                Array.Clear(SuccessTimes, 0, SuccessTimes.Length);
                Array.Clear(Outcomes, 0, Outcomes.Length);

                SuccessIndex = 0;
                SuccessCount = 0;
                OutcomeIndex = 0;
                OutcomeCount = 0;
            }
        }
    }

    public sealed class EvaluationSample
    {
        public DateTime TimeUtc;
        public string ProbeName;
        public string Host;
        public double RttMs;
        public bool Success;
        public bool Timeout;
        public bool Exception;
        public bool Burst;
    }

    public sealed class EvaluationStats
    {
        public int TotalSamples;
        public int SuccessCount;
        public int TimeoutCount;
        public int ExceptionCount;

        public int BurstSampleCount;
        public int BurstSuccessCount;
        public int BurstTimeoutCount;
        public int BurstExceptionCount;

        public double SuccessRate;
        public double TimeoutRate;
        public double ExceptionRate;

        public double BurstSuccessRate;
        public double BurstTimeoutRate;
        public double BurstExceptionRate;

        public double MinMs = -1;
        public double MedianMs = -1;
        public double P90Ms = -1;
        public double P95Ms = -1;
        public double MaxMs = -1;
        public double JitterMs = -1;

        public bool IsValid;

        public EvaluationStats Clone()
        {
            return (EvaluationStats)MemberwiseClone();
        }
    }

    public enum FastPingHealthState
    {
        Healthy,
        OffBaseline,
        Warning,
        Critical,
        Stale
    }

    public enum FastPingMissStatus
    {
        None, Expected, Unverified, Corroborated
    }

    public sealed class FastPingState
    {
        public string MeasurementTarget;
        public bool MeasurementHeld;
        public bool MeasurementStale;
        public double MeasurementBaselineMs = -1;
        public double MeasurementFloorMs = -1;
        public double MeasurementJitterMs = -1;
        public double MeasurementBadQualityRate;
        public double PrimaryLastSampleMs = -1;
        public double SecondaryLastSampleMs = -1;
        public FastPingMissStatus PrimaryMissStatus;
        public FastPingMissStatus SecondaryMissStatus;
        public bool HasCorroboratedMiss => PrimaryMissStatus == FastPingMissStatus.Corroborated ||
            SecondaryMissStatus == FastPingMissStatus.Corroborated;
        public bool BothMissesCorroborated => PrimaryMissStatus == FastPingMissStatus.Corroborated &&
            SecondaryMissStatus == FastPingMissStatus.Corroborated;

        public string PrimaryTarget;
        public string SecondaryTarget;

        public double PrimaryInstantMs;
        public double PrimaryStableMs;
        public double PrimaryFloorMs;
        public double PrimaryBaselineMs;
        public double PrimaryJitterMs;
        public double PrimaryLossRate;
        public double PrimaryBadQualityRate;
        public double PrimaryConfidence;

        public double SecondaryInstantMs;
        public double SecondaryStableMs;
        public double SecondaryFloorMs;
        public double SecondaryBaselineMs;
        public double SecondaryJitterMs;
        public double SecondaryLossRate;
        public double SecondaryBadQualityRate;
        public double SecondaryConfidence;

        public double TunnelLatencyMs;

        public double InstantPingMs;
        public double StablePingMs;
        public double FloorPingMs;
        public double BaselinePingMs;
        public double JitterMs;
        public double DisplayedPingMs;
        public double LossRate;
        public double BadQualityRate;
        public double Confidence;

        public double PrimarySecondaryDivergenceMs;

        public bool PrimaryFresh;
        public bool SecondaryFresh;
        public bool SpikeDetected;
        public bool IsStale;
        public bool OffBaseline;
        public bool IsEvaluationMode;

        public DateTime LastControlTimeoutUtc;
        public int ControlTimeoutCount;
        public bool ControlHasResults;
        public DateTime ControlLastSuccessUtc;
        public double ControlRttMs = -1;
        public double ControlLossRate = -1;
        public bool ControlIsStale;

        public FastPingHealthState HealthState;

        public FastPingState Clone()
        {
            return (FastPingState)MemberwiseClone();
        }
    }
}

