"""Inventory of Cyrillic string literals in the app code (see list-ui-literals.sh)."""
import os
import re
import sys

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
PROJECTS = ["src/PocketMusic", "src/PocketMusic.Android", "src/PocketMusic.Core"]
# Comments and character literals are consumed along with strings, so examples in comments never count.
TOKENS = re.compile(r'(?s)//[^\r\n]*|/\*.*?\*/|\'(?:\\.|[^\'\\])*\'|(?P<text>\$?(?:"{3,}.*?"{3,}|@"(?:""|[^"])*"|"(?:\\.|[^"\\\r\n])*"))')
CYRILLIC = re.compile("[\u0400-\u04FF]")


def exceptions():
    result = {}
    with open(os.path.join(ROOT, "scripts", "ui-literal-exceptions.txt"), encoding="utf-8") as lines:
        for line in lines:
            line = line.rstrip("\n")
            if line and not line.startswith("#"):
                path, reason = line.split("\t", 1)
                result[path] = reason
    return result


def literals():
    for project in PROJECTS:
        for directory, dirs, files in os.walk(os.path.join(ROOT, project)):
            dirs[:] = sorted(d for d in dirs if d not in ("bin", "obj"))
            for name in sorted(files):
                if not name.endswith((".cs", ".java")):
                    continue
                path = os.path.join(directory, name)
                source = open(path, encoding="utf-8").read()
                for match in TOKENS.finditer(source):
                    text = match.group("text")
                    if text and CYRILLIC.search(text):
                        line = source.count("\n", 0, match.start()) + 1
                        yield os.path.relpath(path, ROOT), line, text


def main():
    summary = "--summary" in sys.argv[1:]
    known = exceptions()
    counts = {"interface": 0, "not interface": 0}
    for path, line, text in literals():
        reason = known.get(path)
        mark = "not interface" if reason else "interface"
        counts[mark] += 1
        if not summary:
            shown = text if len(text) <= 100 else text[:97] + "..."
            print(f"{path}:{line}\t{mark}{' (' + reason + ')' if reason else ''}\t{shown}")
    print(f"interface: {counts['interface']}, not interface: {counts['not interface']}")


main()
