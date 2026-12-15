# Confirmed boost periods (#559)

The synthetic headless performance view shows three confirmed boost periods in
both the live resource lines and the CPU, memory and GPU history. Two periods
have ended; the final one is ongoing. The GPU line includes missing readings.
The 1,000 px captures and 844 px captures use the same invented tab, resource
readings and 32 GB memory scale. No agent, microphone, WSL restart or real
process-priority operation is started by the evidence test.

`boost-history-{sv,en}-1000.png` are the overview captures.
`boost-hover-{sv,en}-1000.png` show the histogram's exact overlapping boost time
and the ongoing label. `boost-spark-hover-{sv,en}-1000.png` show the measured
point's boost status. The 844 px overview captures check the narrower layout.

Reproduce the captures and focused checks from the repository root:

```sh
BOOSTERAI_BOOST_EVIDENCE=/tmp/booster-559-evidence setsid --wait dotnet test tests/BoosterAI.Tests -c Release --filter 'FullyQualifiedName~ResourceBoostTests|FullyQualifiedName~ResourceHistoryTests|FullyQualifiedName~ResourceGaugeTests|FullyQualifiedName~BoostTests|FullyQualifiedName~ChartHoverTests|FullyQualifiedName~ChartTimeLinkTests|FullyQualifiedName~LocTests|FullyQualifiedName~ThemeTokenTests' --nologo
dotnet build src/BoosterAI -c Release --no-restore --nologo
```

Verification: 180 focused tests passed, zero failures or skips. The application
Release build passed with zero warnings and errors. The test project reports
pre-existing analyzer warnings in unrelated files. Full Linux and Windows suites
are the integration owner's gate.

Confirmed `IsBoosted` transitions, after priority acknowledgement, are stored
separately from measurements in the tab's existing in-memory history. Offers,
pending requests and failed priority changes add no period. Intervals retain
up to the existing 30 minutes and are capped at 1,024 entries. Historical
measurements without boost metadata remain unmarked. Resource values, missing
readings and vertical scales are unchanged.

An in-place CLI restart can keep the same confirmed, prioritized shell; that
real boost remains one continuous period. A stopped boost closes the interval;
a newly confirmed boost starts another. No extra priority or restart behavior
is introduced. Whole-WSL GPU charts still represent all WSL GPU usage: their
bands describe this tab's boost time, not a boost to all WSL processes.

Timestamped sparkline points and bands use the same actual time scale within
the existing occupied plot width. Legacy or unordered timestamps retain the
index-based layout and do not get temporal bands. The histogram hover reports
only the overlapping boost portion of its interval; it does not claim that the
interval's peak necessarily happened during boost.
