# BOOST (#525): makes the boosted tabs' process trees the only ones with raised CPU priority. Run as root in the tabs' WSL
# distribution with one argument per tab: "+<shell pid>:<start time>" boosts it, "-<shell pid>:<start time>" takes its boost back.
# Every thread of those trees at the normal priority is raised; everything else that runs under a BoosterAI tab and still has the
# boost's priority goes back to normal, also after a crash. Other priorities, and processes outside the tabs, are never changed.
import json, os, sys
BOOST, NORMAL = -5, 0
MARKS = (b'BS_LOG=', b'BOOSTERAI_TAB_PROTOCOL=')
def scan():
    procs = {}
    for name in os.listdir('/proc'):
        if not name.isdigit(): continue
        try:
            with open('/proc/%s/stat' % name, 'rb') as f: fields = f.read().rsplit(b')', 1)[1].split()
            procs[int(name)] = (int(fields[1]), int(fields[19]))
        except (OSError, IndexError, ValueError): pass
    return procs
def tree(procs, root):
    children = {}
    for pid, (parent, _) in procs.items(): children.setdefault(parent, []).append(pid)
    found, stack = set(), [root]
    while stack:
        pid = stack.pop()
        if pid in found: continue
        found.add(pid)
        stack.extend(children.get(pid, ()))
    return found
def change(pid, old, new):
    # Linux keeps the priority per thread, so every task is set, not only the first.
    count = 0
    try: tasks = os.listdir('/proc/%d/task' % pid)
    except OSError: return 0
    for task in tasks:
        try:
            if os.getpriority(os.PRIO_PROCESS, int(task)) == old:
                os.setpriority(os.PRIO_PROCESS, int(task), new)
                count += 1
        except OSError: pass
    return count
def marked(pid):
    try:
        with open('/proc/%d/environ' % pid, 'rb') as f: return any(v.startswith(MARKS) for v in f.read().split(b'\0'))
    except OSError: return False
def has_boost(pid):
    try: tasks = os.listdir('/proc/%d/task' % pid)
    except OSError: return False
    for task in tasks:
        try:
            if os.getpriority(os.PRIO_PROCESS, int(task)) == BOOST: return True
        except OSError: pass
    return False
def in_tab(procs, pid):
    seen = set()
    while pid > 1 and pid in procs and pid not in seen:
        if marked(pid): return True
        seen.add(pid)
        pid = procs[pid][0]
    return False
def tabs(sign): return [tuple(int(n) for n in arg[1:].split(':')) for arg in sys.argv[1:] if arg[0] == sign]
wanted, ended = tabs('+'), tabs('-')
raised = lowered = 0
live = []
# A thread or process that starts during a pass may miss it; its parent has the boost by the next one.
for _ in range(5):
    procs = scan()
    live = [pid for pid, start in wanted if pid in procs and procs[pid][1] == start]
    boosted = set()
    for pid in live: boosted |= tree(procs, pid)
    # The shells themselves have no mark in the environment they started with, so an ended tab is named.
    released = set()
    for pid, start in ended:
        if pid in procs and procs[pid][1] == start: released |= tree(procs, pid)
    changed = sum(change(pid, NORMAL, BOOST) for pid in boosted)
    raised += changed
    for pid in procs:
        if pid in boosted or not has_boost(pid) or not (pid in released or in_tab(procs, pid)): continue
        n = change(pid, BOOST, NORMAL)
        lowered += n
        changed += n
    if not changed: break
live = [pid for pid in live if has_boost(pid)]
print('BOOSTERAI_BOOST=' + json.dumps({'boosted': live, 'raised': raised, 'lowered': lowered}))
