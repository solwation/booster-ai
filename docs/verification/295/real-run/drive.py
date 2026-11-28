import os, pty, sys, time, select, re, signal
R = sys.argv[1]
log = os.path.join(R, "tab1.log")
tl = open(os.path.join(R, "timeline.txt"), "w")
def note(s):
    line = "%d %s" % (time.time()*1000, s); print(line, flush=True); tl.write(line+"\n"); tl.flush()
env = {k: v for k, v in os.environ.items() if not k.startswith("CLAUDECODE")}
env["TERM"] = "xterm-256color"
cmd = ["claude", "--settings", os.path.join(R, "tab1.claude.json"), "--permission-mode", "default",
       "Run exactly this shell command with the Bash tool and nothing else: touch made-by-claude.txt"]
pid, fd = pty.fork()
if pid == 0:
    os.chdir(os.path.join(R, "work")); os.execvpe(cmd[0], cmd, env)
import fcntl, termios, struct
fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 40, 120, 0, 0))
buf = b""; start = time.time(); state = "start"; prompt_at = None
def logtext():
    try: return open(log).read()
    except OSError: return ""
def clean(b): return re.sub(rb"\x1b\[[0-9;?]*[a-zA-Z]|\x1b\][^\x07]*\x07", b"", b).decode("utf-8", "replace")
trusted = False
last_enter = 0
seen = set(); mark = 0
while time.time() - start < 120:
    r, _, _ = select.select([fd], [], [], 0.2)
    if r:
        try: b = os.read(fd, 65536)
        except OSError: break
        if not b: break
        buf += b
    t = clean(buf[-20000:])
    n = re.sub(r"\s+", "", t)
    if state == "start":
        for k in ("Choosethetextstyle", "PressEntertocontinue", "Doyoutrust", "trustthisfolder", "Yes,Itrust", "Securitynotes", "Usethisterminal", "Selectloginmethod", "Detectedacustom", "APIkey"):
            if k in re.sub(r"\s+", "", clean(buf[mark:])) and k not in seen and time.time() - last_enter > 2:
                key = b"\x1b[B" if "trust" in k.lower() else b"\r"
                time.sleep(0.8); note("onboarding screen (%s) -> %r" % (k, key)); os.write(fd, key)
                if key != b"\r": time.sleep(0.5); os.write(fd, b"\r")
                last_enter = time.time(); seen.add(k); mark = len(buf); break
    if state == "start" and re.search(r"Doyouwantto(proceed|makethisedit|create)", n):
        state = "prompt"; prompt_at = time.time(); note("permission prompt visible")
    if state == "prompt" and " approval " in logtext():
        note("approval logged (%.1f s after the prompt showed)" % (time.time() - prompt_at))
        time.sleep(1); ansk = os.environ.get("ANSWER", "1").encode(); note("answer %r" % ansk); os.write(fd, ansk); state = "answered"; ans = time.time()
    if state == "answered" and " resumed" in logtext():
        note("resumed logged (%.1f s after the answer)" % (time.time() - ans)); state = "resumed"
    if state == "answered" and time.time() - ans > 20:
        note("nothing after 20 s; log tail: " + logtext().strip().split("\n")[-1][:60]); state = "stuck"
    if state == "stuck":
        note("typing a key in the tab (no bs_pty here, so it is not logged)"); break
    if state == "resumed" and re.search(r"\d+ (idle|waiting)\n?$", logtext().strip() + "\n", re.M) and logtext().strip().split("\n")[-1].split()[1] in ("idle","waiting"):
        note("stop logged: " + logtext().strip().split("\n")[-1]); state = "done"; break
note("end state=" + state)
open(os.path.join(R, "screen-tail.txt"), "w").write(clean(buf[-6000:])); open(os.path.join(R, "screen-raw.bin"), "wb").write(buf)
try: os.kill(pid, signal.SIGTERM); time.sleep(1); os.kill(pid, signal.SIGKILL)
except OSError: pass
os.waitpid(pid, 0)
