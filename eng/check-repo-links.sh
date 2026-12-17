#!/usr/bin/env bash
# Fails if a link to this repository's main branch in the Markdown docs names a file or folder that
# does not exist in the checkout. The wiki (published from wiki/) shows images through
# raw.githubusercontent.com and links to docs/ through github.com, so a rename or delete there would
# otherwise break it silently. Needs no network: it maps each URL to a path in the working tree.
#
# Usage: eng/check-repo-links.sh [path ...]   (default: wiki docs README.md)
set -euo pipefail

cd "$(dirname "$0")/.."
targets=("$@")
if [ ${#targets[@]} -eq 0 ]; then
  targets=(wiki docs README.md)
fi

pattern='https://(raw\.githubusercontent\.com/LukaszStrz/raft-mq/main|github\.com/LukaszStrz/raft-mq/(blob|tree)/main)/[^])[:space:]"'"'"'<>#?]+'
missing=0
while IFS=: read -r file line url; do
  path="${url#https://raw.githubusercontent.com/LukaszStrz/raft-mq/main/}"
  path="${path#https://github.com/LukaszStrz/raft-mq/blob/main/}"
  path="${path#https://github.com/LukaszStrz/raft-mq/tree/main/}"
  if [ ! -e "$path" ]; then
    echo "::error file=$file,line=$line::Link to a missing file: $url"
    missing=$((missing + 1))
  fi
done < <(grep -rnoE --include='*.md' "$pattern" "${targets[@]}" || true)

if [ "$missing" -gt 0 ]; then
  echo "$missing link(s) name files that do not exist on this branch." >&2
  exit 1
fi
echo "All repository links in ${targets[*]} name existing files."
