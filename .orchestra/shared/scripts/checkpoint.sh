#!/bin/sh
# Save unfinished work where another session can find it: commit it and push it to the
# issue's branch on origin.
#
#   scripts/checkpoint.sh [-m "done so far; next: the next step"] [--branch NAME] [NEW-FILE...]
#
# Run it in the issue's own checkout. Issue and session come from the claim marker,
# <git-dir>/orchestra-claim (issue=owner/repo#57, session=<session ID>). The branch is
# orkester/issue-57 unless --branch names another, such as the one a platform assigned.
#
# All changes to tracked files are committed. A new file is added only when it is named:
# a push can make it public, so the others are listed instead. Without changes and
# without unpushed commits nothing happens; an empty commit is no sign of progress.
# Never forces a push.
#
#   exit 0  pushed, or nothing new to push
#   exit 1  not pushed; a commit already made is kept in this checkout
#   exit 2  wrong use, or no claim marker
#   exit 3  the branch on origin has commits that this checkout lacks: reread the claim
set -u
fail() { code=$1; shift; echo "NOT PUSHED: $*" >&2; exit "$code"; }

message="work in progress"; branch=""
while [ $# -gt 0 ]; do
  case "$1" in
    -m|--branch)
      [ $# -ge 2 ] && [ -n "$2" ] || fail 2 "$1 needs a value"
      if [ "$1" = -m ]; then message=$2; else branch=$2; fi
      shift 2 ;;
    -h|--help) sed -n '2,/^[^#]/{/^#/p;}' "$0"; exit 0 ;;
    --) shift; break ;;
    -*) fail 2 "unknown option $1" ;;
    *) break ;;
  esac
done

gitdir=$(git rev-parse --absolute-git-dir 2>/dev/null) || fail 2 "not in a git checkout"
field() { sed -n "s/^$1=//p" "$gitdir/orchestra-claim" 2>/dev/null | head -n 1 | tr -d '[:space:]'; }
issue=$(field issue); session=$(field session); number=${issue##*#}
case $number in ''|*[!0-9]*) fail 2 "no issue=owner/repo#N in $gitdir/orchestra-claim" ;; esac
[ -n "$session" ] || fail 2 "no session=<session ID> in $gitdir/orchestra-claim"
[ -n "$branch" ] || branch=orkester/issue-$number
git check-ref-format "refs/heads/$branch" || fail 2 "$branch is not a valid branch name"
for name in "$branch" "$(git symbolic-ref -q --short HEAD)"; do
  case $name in main|master) fail 2 "unfinished work never goes on $name" ;; esac
done
[ -z "$(git ls-files -u)" ] || fail 1 "resolve the merge conflicts first"

git add -u || fail 1 "could not add the changes"
if [ $# -gt 0 ]; then git add -- "$@" || fail 1 "could not add the named files"; fi
if ! git diff --cached --quiet; then
  printf 'WIP #%s: %s\n\nOrchestra-Session: %s\n' "$number" "$message" "$session" |
    git commit -q -F - || fail 1 "the commit was refused, for example by a commit hook"
fi
git ls-files --others --exclude-standard --full-name "$(git rev-parse --show-toplevel)" |
  sed 's/^/not included, name it to add it: /'

if [ "$(git rev-list --count HEAD --not --remotes=origin)" -eq 0 ]; then
  echo "Nothing new to push"; exit 0
fi
if output=$(git push origin "HEAD:refs/heads/$branch" 2>&1); then
  echo "PUSHED $(git rev-parse --short HEAD) to $branch"; exit 0
fi
# the commit is safe here; find out whether somebody else has continued on the branch
if git fetch -q origin "refs/heads/$branch" 2>/dev/null &&
   ! git merge-base --is-ancestor FETCH_HEAD HEAD; then
  git log -1 --format="$branch on origin: %h, %cI, %(trailers:key=Orchestra-Session,separator=%x2C)" FETCH_HEAD >&2
  fail 3 "$branch has commits that this checkout lacks. Reread the claim on the issue:" \
    "if it is still yours, merge origin's branch and run this again; otherwise stop"
fi
fail 1 "$output"
