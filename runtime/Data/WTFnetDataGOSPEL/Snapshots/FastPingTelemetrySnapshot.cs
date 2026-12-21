using System;

namespace WTFnetApp
{
    public sealed class FastPingTelemetrySnapshot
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
        public bool EarlyMissWarning => LossRate >= 0.20;
        public string MissSummary => "primary=" + PrimaryMissStatus + ",secondary=" + SecondaryMissStatus;

        public string PrimaryTarget;
        public string SecondaryTarget;

        public double InstantMs = -1;
        public double StableMs = -1;
        public double BaselineMs = -1;
        public double FloorMs = -1;
        public double JitterMs = -1;
        public double DisplayedPingMs = -1;
        public double TunnelLatencyMs = -1;

        public double Confidence = 0;
        public double LossRate = 0;
        public double BadQualityRate = 0;
        public double PrimarySecondaryDivergenceMs = 0;

        public bool SpikeDetected;
        public bool IsStale;
        public bool PrimaryFresh;
        public bool SecondaryFresh;
        public bool IsEvaluationMode;

        // Independent control-ping events, never inferred from FastPing failures.
        public DateTime LastControlTimeoutUtc = DateTime.MinValue;
        public int ControlTimeoutCount;
        public bool ControlHasResults;
        public DateTime ControlLastSuccessUtc = DateTime.MinValue;
        public double ControlRttMs = -1;
        public double ControlLossRate = -1;
        public bool ControlIsStale;

        public double PrimaryInstantMs = -1;
        public double PrimaryStableMs = -1;
        public double PrimaryFloorMs = -1;
        public double PrimaryBaselineMs = -1;
        public double PrimaryJitterMs = -1;
        public double PrimaryLossRate = 0;
        public double PrimaryBadQualityRate = 0;
        public double PrimaryConfidence = 0;

        public double SecondaryInstantMs = -1;
        public double SecondaryStableMs = -1;
        public double SecondaryFloorMs = -1;
        public double SecondaryBaselineMs = -1;
        public double SecondaryJitterMs = -1;
        public double SecondaryLossRate = 0;
        public double SecondaryBadQualityRate = 0;
        public double SecondaryConfidence = 0;

        public string HealthState;
    }
}

