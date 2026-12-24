// A hung test fails by name after this long instead of holding the run until the CI job (30 min) or
// the caller's own timeout kills it with no report. The slowest test on a hosted Windows runner took
// 146 s on 2026-12-24 (EveryUsageFlagIsAccepted), so 5 minutes leaves about 2x headroom there.
// A test that legitimately needs longer sets its own [Timeout].
[assembly: Timeout(300_000)]
