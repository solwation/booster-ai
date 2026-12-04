#!/usr/bin/env python3
"""How many agents the orchestra may run at once right now (#370).

Measures the whole computer, not only this repository's work: on Windows (reached from
WSL through powershell.exe) the total CPU share, sampled a few times, and the free
physical memory; in WSL or Linux the load average per core and MemAvailable. Prints one
line such as

  slots=3 limit=cpu ceiling=4 win_cpu=62% win_free_mem=41% load_per_core=0.35 avail=9.8GB

and exits 0. The conductor runs it before every new dispatch and starts another worker
only while fewer agents than `slots` are active; it never stops a running agent because
the number fell. A failed measurement counts as FALLBACK slots (the old fixed limit).

  python3 .orchestra/capacity.py          # measure and print
  python3 .orchestra/capacity.py --test   # self-test of the thresholds
"""
import os
import shutil
import subprocess
import sys

CEILING = 4
FALLBACK = 2

# (busiest CPU share in %, slots): the first row whose limit the CPU stays under wins.
CPU_STEPS = ((50, 4), (70, 3), (85, 2))
# (minimum free Windows memory in %, minimum WSL MemAvailable in GB, slots). A dotnet
# build plus the test run takes about 2-3 GB per worker.
MEM_STEPS = ((30, 6.0, 4), (20, 4.0, 3), (12, 2.5, 2))


def slots_for(cpu_percent, win_free_percent, avail_gb, ceiling=CEILING):
    """The allowed slots and which limit decided them. None means "not measured"."""
    by_cpu = 1
    if cpu_percent is None:
        by_cpu = ceiling
    else:
        for limit, slots in CPU_STEPS:
            if cpu_percent < limit:
                by_cpu = slots
                break
    by_mem = 1
    free = 100 if win_free_percent is None else win_free_percent
    avail = float("inf") if avail_gb is None else avail_gb
    for min_free, min_avail, slots in MEM_STEPS:
        if free >= min_free and avail >= min_avail:
            by_mem = slots
            break
    slots = max(1, min(ceiling, by_cpu, by_mem))
    limit = "ceiling" if slots == ceiling else "cpu" if by_cpu <= by_mem else "memory"
    return slots, limit


def windows():
    """(total CPU %, free physical memory %) on Windows, or (None, None)."""
    shell = shutil.which("powershell.exe")
    if not shell:
        return None, None
    # CIM class names are not localized, unlike Get-Counter paths on a Swedish Windows.
    script = (
        "$c = 1..3 | ForEach-Object { (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor "
        "-Filter \"Name='_Total'\").PercentProcessorTime; Start-Sleep -Milliseconds 700 }; "
        "$o = Get-CimInstance Win32_OperatingSystem; "
        "'{0} {1}' -f ([math]::Round(($c | Measure-Object -Average).Average)), "
        "([math]::Round(100 * $o.FreePhysicalMemory / $o.TotalVisibleMemorySize))"
    )
    try:
        out = subprocess.run([shell, "-NoProfile", "-NonInteractive", "-Command", script],
                             capture_output=True, text=True, timeout=60).stdout.split()
        return float(out[0]), float(out[1])
    except (OSError, subprocess.SubprocessError, ValueError, IndexError):
        return None, None


def linux():
    """(1-minute load per core, MemAvailable in GB), or None for what could not be read."""
    load = avail = None
    try:
        load = os.getloadavg()[0] / (os.cpu_count() or 1)
    except OSError:
        pass
    try:
        with open("/proc/meminfo") as f:
            for line in f:
                if line.startswith("MemAvailable:"):
                    avail = int(line.split()[1]) / 1024 / 1024
    except (OSError, ValueError):
        pass
    return load, avail


def measure():
    win_cpu, win_free = windows()
    load, avail = linux()
    cpus = [v for v in (win_cpu, None if load is None else load * 100) if v is not None]
    if not cpus and avail is None and win_free is None:
        return FALLBACK, "fallback", win_cpu, win_free, load, avail
    slots, limit = slots_for(max(cpus) if cpus else None, win_free, avail)
    return slots, limit, win_cpu, win_free, load, avail


def fmt(value, pattern):
    return "?" if value is None else pattern % value


def test():
    assert slots_for(10, 60, 12) == (4, "ceiling")
    assert slots_for(60, 60, 12) == (3, "cpu")
    assert slots_for(80, 60, 12) == (2, "cpu")
    assert slots_for(97, 60, 12) == (1, "cpu")
    assert slots_for(10, 22, 12) == (3, "memory")
    assert slots_for(10, 60, 3.0) == (2, "memory")
    assert slots_for(10, 5, 1.0) == (1, "memory")
    assert slots_for(99, 2, 0.1)[0] == 1  # never below 1
    assert slots_for(None, None, None) == (4, "ceiling")  # nothing measured limits nothing by itself
    assert slots_for(10, 60, 12, ceiling=2) == (2, "ceiling")
    print("capacity self-test: ok")


def main():
    if "--test" in sys.argv:
        test()
        return 0
    slots, limit, win_cpu, win_free, load, avail = measure()
    print("slots=%d limit=%s ceiling=%d win_cpu=%s win_free_mem=%s load_per_core=%s avail=%s" % (
        slots, limit, CEILING, fmt(win_cpu, "%.0f%%"), fmt(win_free, "%.0f%%"),
        fmt(load, "%.2f"), fmt(avail, "%.1fGB")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
