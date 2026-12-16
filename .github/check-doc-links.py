#!/usr/bin/env python3
"""Check Markdown links to files in the checkout."""

from pathlib import Path
import re
import subprocess
from urllib.parse import unquote, urlsplit


DESTINATION = r"<([^>]+)>|([^\s)]+)"
INLINE_LINK = re.compile(r"\[[^\]\n]*\]\((?:" + DESTINATION + r")(?:\s+[\"'][^\n]*[\"'])?\)")
REFERENCE_LINK = re.compile(r"^ {0,3}\[[^\]]+\]:\s*(?:" + DESTINATION + r")")
FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})")


def repository_target(root, document, destination):
    try:
        url = urlsplit(destination)
    except ValueError:
        return None
    path = unquote(url.path)
    if url.scheme or url.netloc:
        segments = path.split("/", 5)
        if (
            url.netloc.lower() == "github.com"
            and len(segments) == 6
            and [part.lower() for part in segments[1:3]] == ["knightfall", "scaleset.net"]
            and segments[3] in ("blob", "tree")
            and segments[4] == "main"
        ):
            return root / segments[5]
        return None
    if path and not path.startswith("/"):
        return document.parent / path
    return None


def markdown_links(document):
    fence = ""
    for number, line in enumerate(document.read_text(encoding="utf-8").splitlines(), start=1):
        match = FENCE.match(line)
        if match:
            marker = match[1]
            if not fence:
                fence = marker
            elif marker[0] == fence[0] and len(marker) >= len(fence) and not line[match.end():].strip():
                fence = ""
            continue
        if fence:
            continue
        reference = REFERENCE_LINK.match(line)
        matches = [reference] if reference else INLINE_LINK.finditer(line)
        for link in matches:
            yield number, link[1] or link[2]


def main():
    root = Path(__file__).resolve().parents[1]
    files = subprocess.check_output(
        ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "*.md", "*.mdc"],
        cwd=root,
    )
    failures = 0
    for name in sorted(set(files.decode().split("\0")) - {""}):
        document = root / name
        if not document.is_file():
            continue
        for number, destination in markdown_links(document):
            target = repository_target(root, document, destination)
            if target is not None and (not target.resolve().is_relative_to(root) or not target.exists()):
                print(f"{name}:{number}: unresolved repository link {destination}")
                failures += 1
    return int(failures > 0)


if __name__ == "__main__":
    raise SystemExit(main())
