#!/usr/bin/env python3
"""Writes notes.json: when each harness released its current version, and the first notes of those that changed.

Usage: harness-release-notes.py <work-dir>, which holds nvchecker's latest.json and the last posted seen.json.
A source that cannot be read costs that harness its date or notes, never the run.
"""
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from itertools import zip_longest
import json
import os
from pathlib import Path
import re
import sys
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET

SHOWN = 5
WIDTH = 200
ROUTINE = re.compile(r"(?:chore|ci|test|tests|docs|build|refactor|style)(?:\([^)]*\))?!?:", re.I)

# Raw pull request lists and contributor credits that follow the notes proper.
CREDIT = re.compile(r"#\d+ |@\S+ made their first contribution")


def request(url, method="GET", token=os.environ.get("GITHUB_TOKEN")):
    headers = {"User-Agent": "harness-releases"}
    if token and url.startswith("https://api.github.com/"):
        headers["Authorization"] = f"Bearer {token}"
    for pause in (2, 10, None):
        try:
            return urllib.request.urlopen(urllib.request.Request(url, headers=headers, method=method), timeout=30)
        except urllib.error.HTTPError as error:
            if error.code == 403 and "Authorization" in headers:
                # An organization can refuse the workflow's token for a repository anyone may read.
                return request(url, method, token=None)
            if error.code < 500 or pause is None:
                raise
            time.sleep(pause)


def fetch(url):
    with request(url) as response:
        return response.read().decode("utf-8", "replace")


def number(version):
    match = re.match(r"\d+(?:\.\d+)*", version)
    return tuple(int(part) for part in match[0].split(".")) if match else ()


def bullets(markdown):
    return [line for line in re.findall(r"^[-*] +(.+)$", markdown, re.M) if not CREDIT.match(line)]


def clean(note):
    note = re.sub(r" by @\S+ in https?://\S+", "", note)
    note = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", note)
    note = re.sub(r"\s*\((?:[\w./-]*#\d+(?:,\s*)?)+\)", "", note)
    note = re.sub(r"https?://\S+", "", note).replace("**", "").strip()
    if len(note) > WIDTH:
        note = note[:WIDTH].rsplit(" ", 1)[0] + "…"
    return note + "`" if note.count("`") % 2 else note


def releases(source):
    """Yields (version number, notes) for each release the source lists."""
    if "github" in source:
        # Pre-releases fill most of some lists, and 100 releases with long notes time out.
        for release in json.loads(fetch(f"https://api.github.com/repos/{source['github']}/releases?per_page=40")):
            tag = release["tag_name"]
            if not release["prerelease"] and re.match(re.escape(source["tag"]) + r"\d", tag):
                yield number(tag[len(source["tag"]):]), bullets(release["body"] or "")
    elif "markdown" in source:
        for section in re.split(r"^## +", fetch(source["markdown"]), flags=re.M)[1:]:
            yield number(section), bullets(section)
    elif "kiro" in source:
        for item in ET.fromstring(fetch(source["kiro"])).iter("item"):
            match = re.search(r"/changelog/cli/(\d+(?:-\d+)+)$", item.findtext("link", ""))
            if match:
                yield number(match[1].replace("-", ".")), re.split(r"(?<=\.) +(?=[A-Z])", item.findtext("description", ""))


def notes(source, old, new):
    found = sorted(((version, lines) for version, lines in releases(source) if number(old) < version <= number(new)),
                   key=lambda release: release[0], reverse=True)
    # One note from each release in turn, so that a long newest one does not hide the rest.
    lines = [line for turn in zip_longest(*(lines for _, lines in found)) for line in turn if line]
    lines.sort(key=lambda line: bool(ROUTINE.match(line)))
    return {"shown": [clean(line) for line in lines[:SHOWN]], "more": max(0, len(lines) - SHOWN)}


def released(source, version):
    """The release date, or today for a vendor that publishes none: the run is daily, so a new version is that recent."""
    if "github" in source:
        release = json.loads(fetch(f"https://api.github.com/repos/{source['github']}/releases/tags/{source['tag']}{version}"))
        return release["published_at"][:10]
    if "dated" in source:
        with request(source["dated"].format(version=version), "HEAD") as response:
            return parsedate_to_datetime(response.headers["Last-Modified"]).astimezone(timezone.utc).date().isoformat()
    return datetime.now(timezone.utc).date().isoformat()


def attempt(name, what, read):
    try:
        return read()
    except Exception as error:
        print(f"{name}: no {what} read: {error!r}", file=sys.stderr)
        return None


def main():
    work = Path(sys.argv[1])
    default = Path(__file__).resolve().parent.parent / ".github/harness-releases/changelogs.json"
    sources = json.loads(Path(os.environ.get("CHANGELOGS", default)).read_text())
    seen = json.loads((work / "seen.json").read_text())["data"] if (work / "seen.json").exists() else {}
    latest = json.loads((work / "latest.json").read_text())["data"]
    result = {}
    for name, source in sources.items():
        old, new = seen.get(name, {}), latest.get(name, {}).get("version")
        if not new:
            continue
        same = old.get("version") == new
        date = (old.get("released") if same else None) or attempt(name, "release date", lambda: released(source, new))
        result[name] = {"released": date}
        if old and not same:
            result[name] |= attempt(name, "release notes", lambda: notes(source, old["version"], new)) or {}
    (work / "notes.json").write_text(json.dumps(result, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
