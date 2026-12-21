using System;

namespace WTFnetApp
{
    public static class NetworkMetricsCalculator
    {
        public static void ResolveFromFastPing(
            UnifiedNetworkState state,
            FastPingState fastPing,
            FastPingSignalAnalyzer.FastPingAggregateSnapshot fastPingsnapshot)
        {
            state.LatencyMs = fastPing.InstantPingMs;
            state.JitterMs = fastPing.MeasurementJitterMs;
            state.BaselineLatencyMs = fastPing.MeasurementBaselineMs;
            state.FloorLatencyMs = fastPing.MeasurementFloorMs;

            // Queue (FastPing derived)
            if (fastPingsnapshot != null && fastPingsnapshot.ValidQueueCount > 0)
            {
                state.QueueDelayMs = fastPingsnapshot.AvgQueueDelayMs;
                state.QueueGrowthMsPerSec = fastPingsnapshot.QueueGrowthMsPerSec;
                state.QueueTrendConfidence = fastPingsnapshot.QueueTrendConfidence;
                state.QueueBuilding = fastPingsnapshot.QueueBuilding;
                state.QueueDraining = fastPingsnapshot.QueueDraining;
            }
            else
            {
                state.QueueDelayMs = -1;
                state.QueueGrowthMsPerSec = 0;
                state.QueueTrendConfidence = 0;
                state.QueueBuilding = false;
                state.QueueDraining = false;
            }

            state.DisplayedPingMs = fastPing.InstantPingMs;
            state.Confidence = fastPing.Confidence;
            // Independent observed ICMP timeout rate for diagnostics only.
            state.LossRate = fastPing.ControlLossRate;
            state.BadQualityRate = fastPing.MeasurementBadQualityRate;
            state.SpikeDetected = fastPing.SpikeDetected;
            state.IsStale = fastPing.MeasurementStale;

            state.PrimaryLatencySource = "fastping";
            state.PrimaryJitterSource = "fastping";
            state.PrimaryConfidenceSource = "fastping";
        }

        public static void ResolveFromSpeedify(UnifiedNetworkState state, MetricsSnapshot snapshot)
        {
            state.LatencyMs = ChoosePositive(
                snapshot.AggregateLatencyMs,
                snapshot.LatencyMs,
                snapshot.Adapter1Latency);

            state.JitterMs = ChoosePositive(
                snapshot.AggregateJitterMs,
                snapshot.Jitter,
                snapshot.MicroJitter);


            state.BaselineLatencyMs = ChoosePositive(
                snapshot.BaseLatencyMs,
                snapshot.DynamicBase,
                0);

            state.FloorLatencyMs = ChoosePositive(
                snapshot.DynamicBase,
                snapshot.BaseLatencyMs,
                0);

            state.DisplayedPingMs = state.LatencyMs;

            state.LossRate = snapshot.PacketLoss >= 0 ? snapshot.PacketLoss : -1;
            state.BadQualityRate = 0;

            state.SpikeDetected =
                (state.LatencyMs > 0 &&
                 state.BaselineLatencyMs > 0 &&
                 state.LatencyMs > state.BaselineLatencyMs + 25)
                ||
                (state.JitterMs > 22 &&
                 state.LatencyMs > 0 &&
                 state.BaselineLatencyMs > 0 &&
                 state.LatencyMs > state.BaselineLatencyMs + 12)
                ||
                (snapshot.AggregateCongested && state.JitterMs > 14);

            state.IsStale = false;

            state.PrimaryLatencySource = "speedify";
            state.PrimaryConfidenceSource = "speedify";

            state.PrimaryJitterSource =
                snapshot.AggregateJitterMs > 0 ? "speedify.aggregate" :
                snapshot.Jitter > 0 ? "speedify.legacy" :
                snapshot.MicroJitter > 0 ? "speedify.micro" :
                "none";
        }

        private static double ChoosePositive(double first, double second, double third)
        {
            if (first > 0) return first;
            if (second > 0) return second;
            if (third > 0) return third;
            return -1;
        }
    }
}

