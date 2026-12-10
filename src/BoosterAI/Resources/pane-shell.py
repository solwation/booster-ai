"""Private stdin control channel and raw PTY output for a BoosterAI Linux/WSL pane."""
import base64
import ctypes
import os
import pty
import pwd
import select
import signal
import struct
import sys
import termios
import fcntl


def stop(signum, frame):
    raise SystemExit(0)


def reap_children():
    # A subreaper adopts orphaned grandchildren, including detached/background jobs.
    # An unreaped direct child's PID cannot be reused under us.
    children_file = f"/proc/self/task/{os.getpid()}/children"
    while True:
        try:
            if os.waitpid(-1, os.WNOHANG)[0]:
                continue
        except ChildProcessError:
            return
        with open(children_file) as child_list:
            for child in child_list.read().split():
                try:
                    os.kill(int(child), signal.SIGKILL)
                except ProcessLookupError:
                    pass
        try:
            os.waitpid(-1, 0)
        except ChildProcessError:
            return


def relay(master, pid):
    # Bound output backpressure without losing the control pipe's EOF on pane close.
    for fd in (0, 1, master):
        os.set_blocking(fd, False)
    lines = bytearray()
    keys = bytearray()
    output = bytearray()
    while True:
        reads, writes, _ = select.select(
            [0] + ([master] if len(output) < 65536 else []),
            ([master] if keys else []) + ([1] if output else []), [], 0.1)
        if 0 in reads:
            part = os.read(0, 65536)
            if not part:
                return
            lines.extend(part)
            while b"\n" in lines:
                line, _, lines = lines.partition(b"\n")
                kind, value = line.split(b" ", 1)
                if kind == b"size":
                    cols, rows = map(int, value.split())
                    fcntl.ioctl(master, termios.TIOCSWINSZ, struct.pack("HHHH", rows, cols, 0, 0))
                elif kind == b"input":
                    keys.extend(base64.b64decode(value))
            if len(keys) + len(lines) > 4 * 1024 * 1024:
                raise BufferError("Terminal input queue is full")
        if master in writes:
            del keys[:os.write(master, keys)]
        if master in reads:
            try:
                data = os.read(master, 16384)
            except OSError:
                data = b""  # Linux returns EIO when the slave closes.
            if not data:
                break
            output.extend(data)
        if 1 in writes:
            del output[:os.write(1, output)]
        # Collect adopted zombies during a long session. The shell's own exit closes its
        # pane session even when a detached job is still continuously writing to the PTY.
        shell_exited = False
        while True:
            try:
                exited, _ = os.waitpid(-1, os.WNOHANG)
            except ChildProcessError:
                break
            if not exited:
                break
            shell_exited |= exited == pid
        if shell_exited:
            while len(output) < 65536 and select.select([master], [], [], 0)[0]:
                try:
                    final = os.read(master, 16384)
                except OSError:
                    break
                if not final:
                    break
                output.extend(final)
            break
    os.set_blocking(1, True)
    while output:
        del output[:os.write(1, output)]


def run():
    # PR_SET_CHILD_SUBREAPER, before forking so even immediately detached jobs belong here.
    if ctypes.CDLL(None).prctl(36, 1, 0, 0, 0) != 0:
        raise RuntimeError("Cannot supervise the shell")
    account = pwd.getpwuid(os.getuid())
    shell = account.pw_shell if sys.argv[1] == "wsl" else "/bin/bash"
    os.chdir(account.pw_dir)
    pid, master = pty.fork()
    if pid == 0:
        os.environ["TERM"] = "xterm-256color"
        os.environ["HOME"] = account.pw_dir
        try:
            os.execl(shell, "-" + os.path.basename(shell))
        except OSError as error:
            print(error, file=sys.stderr, flush=True)
            os._exit(127)
    try:
        signal.signal(signal.SIGTERM, stop)
        signal.signal(signal.SIGHUP, stop)
        relay(master, pid)
    finally:
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        os.close(master)
        reap_children()


if __name__ == "__main__":
    try:
        run()
    except BrokenPipeError:
        pass
