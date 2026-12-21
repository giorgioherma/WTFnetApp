# FastPing measurement authority and ControlProbe corroboration

- The live numeric RTT is the higher of the two current valid FastPing replies
  (no minimum, EMA, tunnel blend or control RTT override). A spike remains
  visible until that target replies again, misses or becomes stale. The selected
  endpoint supplies the live baseline and jitter; both raw readings remain
  available. A zero-millisecond integer reply displays as 1 ms; raw telemetry
  retains the original zero.
- If neither target has a current successful measurement, the last measured
  RTT is explicitly held (prefixed with ~), never replaced with control RTT.
- FastPing's weighted raw miss rate still turns the overlay red at the original
  warning threshold (20%). This is an early hitch warning, not verified loss.
- Each outstanding FastPing timeout is interpreted against a recent control
  result on the same host, newer than its last successful FastPing reply.
  Expected = control replied; Corroborated = control timed out; Unverified =
  missing/expired evidence or a non-timeout probe failure. A new successful
  FastPing reply immediately clears its outstanding miss. One corroborated
  target warns; both corroborated targets are critical.
- The overlay labels expected misses as fast miss, unverified as checking,
  and corroborated as ICMP TO. Control failure alone cannot mark valid FastPing
  RTT stale. Held and unavailable measurements are gray except for the red
  early warning or corroborated failure.
- Raw FastPing outcomes, timings, misses, confidence and independent control
  CSV are preserved. Unified CSV health_reason/notes carry per-target miss
  interpretation, control diagnostics, selected target and held status. The
  unified loss column remains observed control ICMP timeout rate, not game UDP
  loss. Raw early-miss rate continues in fp_loss and probe comparison.
- Existing adaptive timeouts, intervals, backoff, control cadence, route
  selection and stable/raw route evaluation aggregates are unchanged. Live
  classification no longer treats raw FastPing misses alone as corroborated
  loss. Analyzer event logs label the raw miss rate explicitly.

Regression: the Windows build workflow executes tests/FastPingAuthority.ps1
against the Release assembly without sending network probes.
