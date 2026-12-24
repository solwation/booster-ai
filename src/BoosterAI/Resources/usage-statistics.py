"""Project recent CLI JSONL logs to token counts. Contents and paths stay in this process."""
import base64
import datetime as dt
import functools
import itertools
import json
import os
import re
import stat
import sys
import time

MAX_ENTRIES = 20_000
MAX_FILES = 400
MAX_BYTES = 192 * 1024 * 1024
MAX_FILE_BYTES = 12 * 1024 * 1024
MAX_LINE = 1024 * 1024
MAX_ROWS = 40_000
MAX_COUNT = 1_000_000_000_000
MODEL = re.compile(r'[A-Za-z0-9][A-Za-z0-9_.:/@+\-]{0,119}\Z')


def obj(value):
    return value if isinstance(value, dict) else {}


def ident(value):
    return value if isinstance(value, str) and 0 < len(value) <= 160 else None


def model_id(value):
    return value if isinstance(value, str) and MODEL.fullmatch(value) else None


def timestamp(value):
    if not isinstance(value, str) or len(value) > 40:
        return None
    try:
        parsed = dt.datetime.fromisoformat(value.replace('Z', '+00:00'))
        return int(parsed.timestamp() * 1000) if parsed.tzinfo is not None else None
    except (ValueError, OverflowError, OSError):
        return None


def count(usage, key, optional=False):
    value = usage.get(key, 0 if optional else None)
    if type(value) is int and 0 <= value <= MAX_COUNT:
        return value
    raise ValueError('invalid token count')


def codex_counts(usage):
    value = obj(usage)
    # Codex's input already includes cached input. Output already includes reasoning.
    return count(value, 'input_tokens'), count(value, 'output_tokens')


def claude_counts(usage):
    # Anthropic reports uncached input, cache creation and cache reads as separate fields.
    return (count(usage, 'input_tokens') + count(usage, 'cache_creation_input_tokens', True)
            + count(usage, 'cache_read_input_tokens', True), count(usage, 'output_tokens'))


@functools.lru_cache(maxsize=4096)
def canonical(path):
    return os.path.realpath(os.path.expanduser(path))


def abs_path(value):
    return isinstance(value, str) and 0 < len(value) <= 4096 and '\x00' not in value and value.startswith('/')


class Report:
    def __init__(self, request):
        self.agent = request['agent']
        self.since = request['since']
        self.until = request['until']
        self.deadline = time.monotonic() + 8
        self.partial = False
        self.io_errors = False
        self.opened_file = False
        self.remaining = MAX_BYTES
        self.direct = {}
        self.legacy = {}
        self.first_modern = {}
        self.older = set()
        self.tab_dirs = {}
        # A current path match is useful context. Shared directories have no single tab owner.
        for index, path in enumerate(request['tabPaths']):
            if isinstance(path, str) and (abs_path(path) or path == '~' or path.startswith('~/')):
                key = canonical(path)
                self.tab_dirs[key] = index if key not in self.tab_dirs else None

    def tab(self, cwd):
        return self.tab_dirs.get(canonical(cwd)) if abs_path(cwd) else None

    def roots(self, directory):
        if not directory:
            env, default = ('CODEX_HOME', '~/.codex') if self.agent == 'codex' else ('CLAUDE_CONFIG_DIR', '~/.claude')
            directory = os.environ.get(env) or default
        names = ('sessions', 'archived_sessions') if self.agent == 'codex' else ('projects',)
        return [canonical(os.path.join(directory, name)) for name in names]

    def scan(self, roots):
        files = []
        remaining = MAX_ENTRIES
        pending = [(root, 0) for root in dict.fromkeys(roots)]
        while pending:
            directory, depth = pending.pop()
            try:
                with os.scandir(directory) as entries:
                    for entry in entries:
                        if remaining <= 0 or time.monotonic() >= self.deadline:
                            self.partial = True
                            return files
                        remaining -= 1
                        try:
                            if entry.is_dir(follow_symlinks=False):
                                if depth < 4 and (self.agent == 'codex' or depth == 0 or entry.name == 'subagents' or depth == 1):
                                    pending.append((entry.path, depth + 1))
                            elif entry.name.endswith('.jsonl') and (self.agent != 'codex' or entry.name.startswith('rollout-')):
                                info = entry.stat(follow_symlinks=False)
                                if stat.S_ISREG(info.st_mode) and info.st_mtime * 1000 >= self.since:
                                    files.append((info.st_mtime, entry.path, info.st_size))
                        except OSError:
                            self.partial = self.io_errors = True
            except FileNotFoundError:
                pass
            except OSError:
                self.partial = self.io_errors = True
        return files

    def records(self, handle, length):
        end = handle.tell() + length
        while handle.tell() < end:
            if time.monotonic() >= self.deadline:
                self.partial = True
                break
            allowed = min(MAX_LINE + 1, end - handle.tell())
            line = handle.readline(allowed)
            if not line:
                break
            if not line.endswith(b'\n'):
                if len(line) > MAX_LINE:
                    self.partial = True
                    while handle.tell() < end:
                        tail = handle.readline(min(MAX_LINE, end - handle.tell()))
                        if not tail or tail.endswith(b'\n'):
                            break
                continue  # An oversized line or an unfinished append.
            if not any(marker in line for marker in (b'"assistant"', b'"session_meta"', b'"turn_context"', b'"token_count"', b'"token_usage_record"')):
                continue
            try:
                yield obj(json.loads(line))
            except (ValueError, RecursionError):
                self.partial = True

    def read(self, path, size):
        flags = os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW
        with os.fdopen(os.open(path, flags), 'rb') as handle:
            info = os.fstat(handle.fileno())
            if not stat.S_ISREG(info.st_mode):
                return
            self.opened_file = True
            size = min(size, info.st_size)  # Stop at the scan snapshot while an agent may be appending.
            allowance = min(self.remaining, MAX_FILE_BYTES)
            self.remaining -= min(size, allowance)
            if size <= allowance:
                yield from self.records(handle, size)
                return
            self.partial = True
            head = min(128 * 1024, allowance // 4) if self.agent == 'codex' else 0
            # Codex's metadata and initial cwd are at the start. Only parse metadata here;
            # a legacy counter in the tail needs its own baseline after the skipped interval.
            if head:
                for record in self.records(handle, head):
                    if record.get('type') == 'session_meta':
                        yield record
                        break
            handle.seek(size - (allowance - head) - 1)
            if handle.read(1) != b'\n':
                while handle.tell() < size:
                    tail = handle.readline(min(MAX_LINE, size - handle.tell()))
                    if not tail or tail.endswith(b'\n'):
                        break
            yield None
            yield from self.records(handle, size - handle.tell())

    def in_range(self, at):
        return at is not None and self.since <= at <= self.until

    def add_direct(self, key, row):
        if len(self.direct) >= MAX_ROWS and key not in self.direct:
            self.partial = True
            return
        old = self.direct.get(key)
        if old is None:
            self.direct[key] = row
            return
        # Claude can write several content blocks with the same API response id. A copied
        # response may carry a different cwd. Keep its earliest time, but no arbitrary tab.
        at, model, tab, inp, out = row
        old_at, old_model, old_tab, old_in, old_out = old
        if (old_in, old_out) != (inp, out) and self.agent == 'codex':
            self.partial = True
        bigger = (inp + out, out) > (old_in + old_out, old_out)
        self.direct[key] = (min(at, old_at), model if model == old_model else None, tab if tab == old_tab else None,
                            inp if bigger else old_in, out if bigger else old_out)

    def claude(self, records):
        for record in records:
            if record is None or record.get('type') != 'assistant' or record.get('isApiErrorMessage') is True:
                continue
            at = timestamp(record.get('timestamp'))
            message = obj(record.get('message'))
            usage = obj(message.get('usage'))
            if at is not None and at < self.since:
                # A response that began before `since` belongs to the earlier period, whatever its later blocks say.
                key = ident(message.get('id')) or ident(record.get('requestId'))
                if key is not None and len(self.older) < MAX_ROWS:
                    self.older.add(key)
                continue
            if not self.in_range(at) or not usage:
                continue
            try:
                inp, out = claude_counts(usage)
            except ValueError:
                self.partial = True
                continue
            if inp + out == 0:
                continue
            key = ident(message.get('id')) or ident(record.get('requestId'))
            if key is None:
                self.partial = True
                continue
            self.add_direct(key, (at, model_id(message.get('model')), self.tab(record.get('cwd')), inp, out))

    def codex(self, records):
        session, started, cwd, tab, model = None, None, None, None, None
        previous = (0, 0)
        for record in records:
            if record is None:
                previous, model = None, None
                continue
            kind = record.get('type')
            payload = obj(record.get('payload'))
            if kind == 'session_meta' and session is None:
                session = ident(payload.get('id'))
                started = timestamp(payload.get('timestamp'))
                cwd = payload.get('cwd')
                tab = self.tab(cwd)
                continue
            at = timestamp(record.get('timestamp'))
            # A fork can carry a copy of the source thread's old history.
            if session is None or at is None or started is not None and at < started:
                continue
            if kind == 'turn_context':
                model = model_id(payload.get('model'))
                tab = self.tab(payload.get('cwd', cwd))
            elif kind == 'token_usage_record':
                try:
                    inp, out = codex_counts(payload.get('usage'))
                except ValueError:
                    self.partial = True
                    continue
                if payload.get('thread_id') not in (None, session):
                    continue
                key = ident(payload.get('response_id'))
                if key is None:
                    continue  # A legacy token_count may cover this response.
                self.first_modern[session] = min(at, self.first_modern.get(session, at))
                if self.in_range(at) and inp + out > 0:
                    self.add_direct(key, (at, model_id(payload.get('model')), tab, inp, out))
            elif kind == 'event_msg' and payload.get('type') == 'token_count':
                info = obj(payload.get('info'))
                if not info:
                    continue  # Rate-limit-only event.
                try:
                    total = codex_counts(info.get('total_token_usage'))
                    last = codex_counts(info.get('last_token_usage'))
                except ValueError:
                    self.partial = True
                    continue
                baseline, previous = previous, total
                if not self.in_range(at) or total == baseline:
                    continue
                if baseline is None:
                    continue  # No preceding count in this bounded tail.
                delta = (total[0] - baseline[0], total[1] - baseline[1])
                if delta != last or min(delta) < 0:
                    # No safe single-response model/time attribution across gaps or resets.
                    if session not in self.first_modern:
                        self.partial = True
                    continue
                key = session, at, total
                if len(self.legacy) < MAX_ROWS:
                    row = (at, model, tab, *delta)
                    old = self.legacy.setdefault(key, row)
                    if old != row:
                        self.legacy[key] = (at, model if old[1] == model else None, tab if old[2] == tab else None, *delta)
                else:
                    self.partial = True

    def collect(self, directory, other_directories):
        roots = self.roots(directory)
        for other in other_directories:
            for left, right in itertools.product(roots, self.roots(other)):
                if os.path.commonpath((left, right)) in (left, right):
                    return {'state': 'shared', 'rows': []}
                try:
                    if os.path.samefile(left, right):
                        return {'state': 'shared', 'rows': []}
                except FileNotFoundError:
                    pass
                except OSError:
                    self.partial = True
        files = self.scan(roots)
        self.partial |= len(files) > MAX_FILES
        parse = self.codex if self.agent == 'codex' else self.claude
        for _, path, size in sorted(files, reverse=True)[:MAX_FILES]:
            if self.remaining <= 0 or time.monotonic() >= self.deadline:
                self.partial = True
                break
            try:
                parse(self.read(path, size))
            except OSError:
                self.partial = self.io_errors = True
        # New Codex logs may have both formats. Use legacy events only before the thread's first response record.
        rows = [row for key, row in self.direct.items() if key not in self.older]
        rows.extend(row for (session, _, _), row in self.legacy.items() if row[0] < self.first_modern.get(session, float('inf')))
        self.partial |= len(rows) > MAX_ROWS
        rows.sort(key=lambda row: row[0], reverse=True)
        # A missing log folder is valid empty history. A source that could not be opened is not.
        state = 'unavailable' if self.io_errors and not self.opened_file else 'partial' if self.partial else 'ok'
        return {'state': state, 'rows': rows[:MAX_ROWS]}


def main():
    request = json.loads(base64.b64decode(sys.argv[1]))
    report = Report(request)
    print('BOOSTER_TOKEN_STATS=' + json.dumps(report.collect(request['directory'], request['otherDirectories']), separators=(',', ':')))


if __name__ == '__main__':
    main()
