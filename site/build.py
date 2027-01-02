#!/usr/bin/env python3
"""Builds the website of Pocket Music into docs/ (served by GitHub Pages).

Usage: python3 site/build.py [--check]

Sources: site/content/<lang>/<slug>.html, each with a header comment of "key: value" lines, and CHANGELOG.md.
Output: docs/<slug>/index.html (Russian), docs/en/<slug>/index.html (English), the changelog pages and its Atom feed,
sitemap.xml, llms.txt and llms-full.txt. docs/t/ (the share page), docs/404.html and docs/assets/ are left as they are.
The styles (docs/assets/site.css) and the script (docs/assets/site.js) are written into every page, so a page needs no request for them.
With --check nothing is written: the build only reports problems (broken links, forbidden characters, headings, pictures).

In the texts: {{shot:name|alt|kind}} is a picture of docs/assets/shots, {{card:slug}} a card that leads to a page, or
{{card:slug#anchor|icon|title|text}} with words of its own, {{download}} the button, @/slug in a link the address of a page.
In guides, features and questions every h2 with what follows becomes a section by itself, and every h3 a section inside it.
"""
import datetime as dt
import html
import json
import os
import re
import subprocess
import sys
from html.parser import HTMLParser
from urllib.parse import quote

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CONTENT = os.path.join(ROOT, "site", "content")
DOCS = os.path.join(ROOT, "docs")
SITE = "https://tsarev-is.github.io"
BASE = "/PocketMusic/"
REPO = "https://github.com/tsarev-is/PocketMusic"
RELEASES = REPO + "/releases/latest"
LATEST_DESKTOP = REPO + "/releases/download/desktop-latest/"
LINUX, WINDOWS = LATEST_DESKTOP + "PocketMusic-x86_64.AppImage", LATEST_DESKTOP + "PocketMusic-Setup-x64.exe"
LANGS = ("ru", "en")
# Marks that make a text look machine-written; the owner does not want them in the texts of the site.
FORBIDDEN = {"—": "em dash", "–": "en dash", "→": "arrow", "←": "arrow", "✓": "check mark",
             "✔": "check mark", "…": "ellipsis"}

T = {
    "ru": {
        "home": "Главная", "features": "Возможности", "guides": "Руководства", "faq": "Вопросы", "changelog": "Что нового",
        "download": "Скачать", "skip": "Перейти к содержимому", "menu": "Меню", "crumbs": "Вы здесь", "all": "Все",
        "on_page": "На странице", "related": "Читайте также", "version": "Версия", "all_files": "Все файлы",
        "foot_about": "Бесплатный музыкальный плеер с открытым кодом для Android, Linux и Windows.",
        "foot_project": "Проект", "source": "Исходный код",
        "releases": "Все выпуски", "license": "Лицензия MIT", "issues": "Сообщить об ошибке",
        "fine": "Pocket Music не связан с YouTube, Spotify, SoundCloud, Bandcamp и Soulseek. Названия сервисов принадлежат их владельцам.",
        "changelog_title": "Что нового в Pocket Music", "changelog_desc": "Все выпуски Pocket Music для телефона и компьютера: версии, даты и число изменений.",
        "changelog_note": "Подробности каждой версии написаны на английском: нажмите на её номер.",
        "feed": "Лента выпусков (Atom)", "added": "Добавлено", "changed": "Изменено", "fixed": "Исправлено", "removed": "Удалено",
        "final": "Попробуйте Pocket Music", "final_text": "Бесплатно, без рекламы и регистрации.",
        "preview": "Pocket Music на компьютере и на телефоне",
        "other_lang": "EN", "other_name": "English", "date_fmt": "{d} {m} {y}",
        "months": ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"],
    },
    "en": {
        "home": "Home", "features": "Features", "guides": "Guides", "faq": "FAQ", "changelog": "What's new",
        "download": "Download", "skip": "Skip to content", "menu": "Menu", "crumbs": "You are here", "all": "All",
        "on_page": "On this page", "related": "Read next", "version": "Version", "all_files": "All files",
        "foot_about": "A free, open source music player for Android, Linux and Windows.",
        "foot_project": "Project", "source": "Source code",
        "releases": "All releases", "license": "MIT license", "issues": "Report a problem",
        "fine": "Pocket Music is not affiliated with YouTube, Spotify, SoundCloud, Bandcamp or Soulseek. Service names belong to their owners.",
        "changelog_title": "What's new in Pocket Music", "changelog_desc": "Every release of Pocket Music for the phone and the computer: new features, changes and fixes.",
        "changelog_note": "",
        "feed": "Release feed (Atom)", "added": "Added", "changed": "Changed", "fixed": "Fixed", "removed": "Removed",
        "final": "Try Pocket Music", "final_text": "Free, with no ads and no sign-up.",
        "preview": "Pocket Music on a computer and on a phone",
        "other_lang": "RU", "other_name": "Русский", "date_fmt": "{d} {m} {y}",
        "months": ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"],
    },
}

ICONS = {
    "download": '<path d="M12 4v11M7 10l5 5 5-5M5 20h14"/>',
    "spark": '<path d="M12 3l1.8 4.9L19 9.7l-5.2 1.8L12 17l-1.8-5.5L5 9.7l5.2-1.8z"/><path d="M19 15l.8 2 2 .8-2 .8-.8 2-.8-2-2-.8 2-.8z"/>',
    "play": '<circle cx="12" cy="12" r="9"/><path d="M10 8.5v7l6-3.5z"/>',
    "library": '<rect x="3" y="4" width="4" height="16" rx="1"/><rect x="9" y="4" width="4" height="16" rx="1"/><path d="M15.5 5.2l3.9-1 3.6 14.6-3.9 1z"/>',
    "shield": '<path d="M12 3l8 3v6c0 4.5-3.3 8.3-8 9-4.7-.7-8-4.5-8-9V6z"/><path d="M9 12l2 2 4-4"/>',
    "radio": '<rect x="3" y="8" width="18" height="12" rx="2"/><path d="M7 8l10-5"/><circle cx="15.5" cy="14" r="2.5"/><path d="M6 12h4M6 16h4"/>',
    "car": '<path d="M5 16l1.5-5.5A2 2 0 0 1 8.4 9h7.2a2 2 0 0 1 1.9 1.5L19 16"/><rect x="3" y="16" width="18" height="4" rx="1.5"/><circle cx="7.5" cy="18" r=".6"/><circle cx="16.5" cy="18" r=".6"/>',
    "share": '<circle cx="18" cy="5" r="2.5"/><circle cx="6" cy="12" r="2.5"/><circle cx="18" cy="19" r="2.5"/><path d="M8.2 10.8l7.6-4.4M8.2 13.2l7.6 4.4"/>',
    "import": '<path d="M12 15V3M7 8l5-5 5 5"/><path d="M4 14v5a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-5"/>',
    "backup": '<path d="M3 12a9 9 0 1 0 3-6.7"/><path d="M3 4v5h5"/><path d="M12 8v4l3 2"/>',
    "search": '<circle cx="11" cy="11" r="7"/><path d="M20 20l-4-4"/>',
    "sliders": '<path d="M4 6h10M18 6h2M4 12h4M12 12h8M4 18h12M20 18h0"/><circle cx="16" cy="6" r="2"/><circle cx="10" cy="12" r="2"/><circle cx="18" cy="18" r="2"/>',
    "users": '<circle cx="9" cy="8" r="3.5"/><path d="M2.5 20a6.5 6.5 0 0 1 13 0"/><path d="M16 4.5a3.5 3.5 0 0 1 0 7M18 14a6.5 6.5 0 0 1 3.5 6"/>',
    "computer": '<rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8M12 16v4"/>',
    "sync": '<path d="M4 9h15M15 5l4 4-4 4M20 15H5M9 11l-4 4 4 4"/>',
    "menu": '<path d="M4 7h16M4 12h16M4 17h16"/>',
}

# How wide a picture stands on the page, by its kind: with it the browser takes the smallest file that is sharp enough.
SIZES = {
    "phone": "250px",
    "window": "(max-width: 860px) calc(100vw - 48px), 620px",
    "hero-window": "(max-width: 688px) calc(100vw - 48px), 640px",
    "hero-phone": "(max-width: 560px) 104px, 180px",
}
LEAST_SIDE = 720  # Search engines take a picture for a large one from this on its short side.
LONGEST_ALT = 110

problems = []


def webp_size(path):
    with open(path, "rb") as f:
        head = f.read(30)
    kind = head[12:16]
    if kind == b"VP8X":
        return int.from_bytes(head[24:27], "little") + 1, int.from_bytes(head[27:30], "little") + 1
    if kind == b"VP8L":
        bits = int.from_bytes(head[21:25], "little")
        return (bits & 0x3FFF) + 1, (bits >> 14 & 0x3FFF) + 1
    return int.from_bytes(head[26:28], "little") & 0x3FFF, int.from_bytes(head[28:30], "little") & 0x3FFF


def img(name, alt, kind="", lead=False):
    """A picture: src is the best file, srcset has the smaller ones that site/images.py has made. A lead one is loaded before the others."""
    folder = os.path.join(DOCS, "assets", "shots")
    best = os.path.join(folder, name + ".webp")
    if not os.path.exists(best):
        problems.append(f"no picture {name}.webp: python3 site/images.py makes it")
        return ""
    width, height = webp_size(best)
    kind = kind or ("window" if width > height else "phone")
    widths = sorted(int(m.group(1)) for m in (re.fullmatch(re.escape(name) + r"-(\d+)\.webp", file) for file in os.listdir(folder)) if m)
    address = f"{BASE}assets/shots/{name}"
    files = [f"{address}-{w}.webp {w}w" for w in widths] + [f"{address}.webp {width}w"]
    return (f'<img class="{kind}" src="{address}.webp" srcset="{", ".join(files)}" sizes="{SIZES[kind]}" width="{width}" height="{height}" '
            f'alt="{html.escape(alt)}" decoding="async"{" fetchpriority=\"high\"" if lead else ""}>')


def icon_rules(names):
    """The icons of a page as one strip of 40 pixel cells: a browser takes over a millisecond for every picture in the styles."""
    # Selector, icon, colour, place in the cell, size.
    cells = [(".button.big", "download", "#06201c", 0, 20), (".burger", "menu", "#eef2f3", 0, 20)]
    cells += [(f".i-{name}", name, "#4fd8c4", 9, 22) for name in names]
    drawn = "".join(f'<g stroke="{color}" transform="translate({at} {i * 40 + at}) scale({size / 24:.4g})">{ICONS[icon]}</g>'
                    for i, (_, icon, color, at, size) in enumerate(cells))
    svg = (f'<svg xmlns="http://www.w3.org/2000/svg" width="40" height="{len(cells) * 40}" fill="none" stroke-width="1.8" '
           f'stroke-linecap="round" stroke-linejoin="round">{drawn}</svg>')
    strip = quote(svg.replace('"', "'"), safe=" =:/'<>()")
    return (f'.button.big::before,.burger::before,.icon::before{{background-image:url("data:image/svg+xml,{strip}")}}'
            + "".join(f"{cell[0]}::before{{background-position:0 -{i * 40}px}}" for i, cell in enumerate(cells) if i))


def styles(page_html):
    """The style sheet for a page: site.css without its comments and spaces, and the icons this page has."""
    with open(os.path.join(DOCS, "assets", "site.css"), encoding="utf-8") as f:
        css = re.sub(r"/\*.*?\*/", "", f.read(), flags=re.S)
    css = re.sub(r"\s+", " ", css)
    css = re.sub(r" ?([{};,]) ?", r"\1", css).replace(": ", ":").replace(";}", "}").strip()
    return css + icon_rules(sorted(set(re.findall(r"\bi-(\w+)", page_html))))


def script():
    """The script for a page: site.js without its comments and indents."""
    with open(os.path.join(DOCS, "assets", "site.js"), encoding="utf-8") as f:
        lines = [line.strip() for line in f]
    return "\n".join(line for line in lines if line and not line.startswith("//"))


def desktop_version():
    with open(os.path.join(ROOT, "src", "PocketMusic.Desktop", "PocketMusic.Desktop.csproj"), encoding="utf-8") as f:
        return re.search(r"<Version>([^<]+)</Version>", f.read()).group(1)


def git_date(path):
    def git(*args):
        try:
            return subprocess.run(["git", *args, "--", path], cwd=ROOT, capture_output=True, text=True).stdout.strip()
        except OSError:
            return ""

    # A text that is not committed yet has changed today.
    return "" if git("status", "--porcelain") else git("log", "-1", "--format=%cs")


def human_date(iso, lang):
    y, m, d = (int(x) for x in iso.split("-"))
    return T[lang]["date_fmt"].format(d=d, m=T[lang]["months"][m - 1], y=y)


def url(lang, slug):
    """Root-relative URL of a page."""
    prefix = BASE if lang == "ru" else BASE + "en/"
    return prefix + (slug + "/" if slug else "")


# ---------- CHANGELOG ----------

def inline_md(text):
    # A path through the menus is written with commas on the site, like the rest of its texts.
    text = text.replace(" → ", ", ").replace("…", "...")
    text = html.escape(text, quote=False)
    text = re.sub(r"`([^`]+)`", r"<code>\1</code>", text)
    text = re.sub(r"\*\*([^*]+)\*\*", r"<strong>\1</strong>", text)
    text = re.sub(r"\[([^\]]+)\]\(([^)]+)\)", r'<a href="\2">\1</a>', text)
    return text


def read_changelog():
    # A version of the computer alone is headed "## [Desktop 1.0.1] - date"; the other headings are versions of the phone.
    releases, current, section = [], None, None
    with open(os.path.join(ROOT, "CHANGELOG.md"), encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            m = re.match(r"^## \[((?:Desktop )?\d+\.\d+\.\d+)\](?: - (\d{4}-\d{2}-\d{2}))?", line)
            if m:
                current = {"version": m.group(1), "anchor": "v" + m.group(1).lower().replace(" ", "-"), "date": m.group(2), "sections": []}
                releases.append(current)
                section = None
                continue
            if line.startswith("## "):
                current = None
                continue
            if current is None:
                continue
            m = re.match(r"^### (\w+)", line)
            if m:
                section = {"kind": m.group(1).lower(), "items": []}
                current["sections"].append(section)
            elif line.startswith("- ") and section is not None:
                section["items"].append(line[2:].strip())
            elif line.startswith("  ") and section is not None and section["items"]:
                section["items"][-1] += " " + line.strip()
    return [r for r in releases if r["date"]]


def latest_phone(changelog):
    return next(r for r in changelog if not r["version"].startswith("Desktop"))


# ---------- pages ----------

def read_pages():
    pages = {}
    for lang in LANGS:
        folder = os.path.join(CONTENT, lang)
        for dirpath, _, files in os.walk(folder):
            for name in files:
                if not name.endswith(".html"):
                    continue
                path = os.path.join(dirpath, name)
                rel = os.path.relpath(path, folder)[:-5].replace(os.sep, "/")
                slug = "" if rel == "index" else re.sub(r"/index$", "", rel)
                with open(path, encoding="utf-8") as f:
                    text = f.read()
                m = re.match(r"\s*<!--(.*?)-->", text, re.S)
                if not m:
                    sys.exit(f"{path}: no header comment")
                meta = {}
                for line in m.group(1).strip().splitlines():
                    if ":" in line:
                        k, v = line.split(":", 1)
                        meta[k.strip()] = v.strip()
                meta.update(lang=lang, slug=slug, body=text[m.end():].strip(), source=path)
                meta["date"] = git_date(path) or dt.date.today().isoformat()
                pages[(lang, slug)] = meta
    return pages


def sections(body, level=2):
    """Puts every heading with what follows it into a section, and the headings a level deeper into sections inside of it."""
    first, *parts = re.split(rf"(?=<h{level}[ >])", body)
    return first + "".join(f"<section>{sections(part, level + 1).strip()}</section>\n" for part in parts) if parts else body


def card(lang, target, pages, level=3, words=None):
    """A card that leads to a page; without words of its own it takes the name and the blurb of the page."""
    slug, _, anchor = target.partition("#")
    page = pages[(lang, slug)]
    name, title, text = words or (page.get("icon", "spark"), page["nav"], page.get("blurb", page["description"]))
    return (f'<article class="card"><h{level} class="icon i-{name}"><a href="{url(lang, slug)}{"#" + anchor if anchor else ""}">{html.escape(title)}</a></h{level}>'
            f'<p>{html.escape(text)}</p></article>')


def children(lang, hub, pages):
    return sorted((p for (l, s), p in pages.items() if l == lang and s.startswith(hub + "/")), key=lambda p: int(p.get("order", 99)))


def expand(body, page, pages, changelog):
    lang, latest = page["lang"], latest_phone(changelog)

    def shot(m):
        name, alt, kind = (m.group(1).split("|") + ["", ""])[:3]
        return img(name, alt, kind, lead=kind == "hero-window")

    def own_card(m):
        target, *words = m.group(1).split("|")
        return card(lang, target, pages, words=words)

    def local(m):
        target, _, frag = m.group(1).partition("#")
        return f'href="{url(lang, target.rstrip("/"))}{"#" + frag if frag else ""}"'

    if page.get("kind") in ("guide", "feature", "faq"):
        body = sections(add_ids(body))
    body = re.sub(r"\{\{shot:([^}]+)\}\}", shot, body)
    body = re.sub(r"\{\{card:([^}]+)\}\}", own_card, body)
    body = body.replace('<div class="table-wrap">', '<div class="table-wrap" tabindex="0">')
    for key, value in {"version": latest["version"], "version_date": human_date(latest["date"], lang), "desktop_version": desktop_version(),
                       "apk": RELEASES, "linux": LINUX, "windows": WINDOWS, "download": download_block(lang, changelog)}.items():
        body = body.replace("{{" + key + "}}", value)
    if "{{children}}" in body:
        body = body.replace("{{children}}", f'<div class="cards">{"".join(card(lang, p["slug"], pages, 2) for p in children(lang, page["slug"], pages))}</div>')
    return re.sub(r'href="@/([^"]*)"', local, body)


def download_block(lang, changelog):
    """The button leads to the page with all files; the script gives it the file for the system of the visitor."""
    t, latest = T[lang], latest_phone(changelog)
    page = url(lang, "download")
    return (f'<p class="cta"><a class="button big" href="{page}" data-download>{t["download"]}</a></p>'
            f'<p class="meta">{t["version"]} {latest["version"]} · {human_date(latest["date"], lang)} · <a href="{page}">{t["all_files"]}</a></p>')


def changelog_body(lang, changelog):
    """The releases. The changelog is written in English, so the Russian page has only what is Russian on it: versions, dates and counts."""
    t, parts = T[lang], []
    for r in changelog:
        title = f'{t["version"]} {r["version"]}'
        if lang == "en":
            text = "".join(f'<section><h3 class="{s["kind"]}">{t.get(s["kind"], s["kind"].title())}</h3><ul>'
                           + "".join(f"<li>{inline_md(i)}</li>" for i in s["items"]) + "</ul></section>" for s in r["sections"])
        else:
            title = f'<a href="{url("en", "changelog")}#{r["anchor"]}" hreflang="en">{title}</a>'
            text = "<p>" + ", ".join(f'{t.get(s["kind"], s["kind"])}: {len(s["items"])}' for s in r["sections"] if s["items"]).capitalize() + "</p>"
        parts.append(f'<article class="release" id="{r["anchor"]}"><h2>{title} '
                     f'<time datetime="{r["date"]}">{human_date(r["date"], lang)}</time></h2>{text}</article>')
    return (f'<p class="note">{t["changelog_note"]}</p>' if t["changelog_note"] else "") + "\n".join(parts)


# ---------- layout ----------

def nav(lang, page, pages):
    t = T[lang]

    def link(slug, label, note=""):
        cur = ' aria-current="page"' if page["slug"] == slug else ""
        return f'<a href="{url(lang, slug)}"{cur}>{label}{f"<small>{html.escape(note)}</small>" if note else ""}</a>'

    def menu(label, hub):
        cur = ' aria-current="true"' if page["slug"].startswith(hub) else ""
        links = "".join(f'<li>{link(p["slug"], html.escape(p["nav"]), p.get("blurb", ""))}</li>' for p in children(lang, hub, pages))
        return f'<details><summary{cur}>{label}</summary><ul class="menu">{links}<li>{link(hub, f"{t["all"]} {label.lower()}")}</li></ul></details>'

    return (f'<ul><li>{menu(t["features"], "features")}</li><li>{menu(t["guides"], "guides")}</li>'
            f'<li>{link("faq", t["faq"])}</li><li>{link("changelog", t["changelog"])}</li></ul>')


def crumbs(page, pages):
    """The way to a page: names and addresses, the page itself last."""
    lang, parts = page["lang"], page["slug"].split("/")
    way = [(T[lang]["home"], url(lang, ""))]
    for i in range(1, len(parts)):
        hub = "/".join(parts[:i])
        if (lang, hub) in pages:
            way.append((pages[(lang, hub)]["nav"], url(lang, hub)))
    return way + [(page.get("nav", page["title"]), url(lang, page["slug"]))]


def pictures(page_html):
    """The pictures of a page as it shows them, for the structured data."""
    out = []
    for tag in re.findall(r"<img [^>]*>", page_html):
        a = {k: html.unescape(v) for k, v in re.findall(r'(\w+)="([^"]*)"', tag)}
        out.append({"@type": "ImageObject", "contentUrl": SITE + a["src"], "width": int(a["width"]), "height": int(a["height"]), "caption": a["alt"]})
    return out


def json_ld(page, pages, changelog, main):
    """Structured data. Search engines compare it with the page: every fact here also stands in its text."""
    lang, slug = page["lang"], page["slug"]
    full, home = SITE + url(lang, slug), SITE + url(lang, "")
    latest, shots, graph = latest_phone(changelog), pictures(main), []
    app = {"@type": "SoftwareApplication", "name": "Pocket Music", "applicationCategory": "MultimediaApplication", "url": home,
           "license": "https://opensource.org/licenses/MIT", "isAccessibleForFree": True, "offers": {"@type": "Offer", "price": "0", "priceCurrency": "USD"}}
    if slug == "":
        owner = {"@id": home + "#organization"}
        graph.append({"@type": "Organization", **owner, "name": "Pocket Music", "url": home, "logo": SITE + BASE + "assets/icon.svg", "sameAs": [REPO]})
        graph.append({"@type": "WebSite", "name": "Pocket Music", "url": home, "inLanguage": lang, "publisher": owner})
        graph.append({**app, "operatingSystem": "Android, Linux, Windows",
                      "description": strip_tags(re.search(r'<p class="lead">(.*?)</p>', main, re.S).group(1)), "downloadUrl": SITE + url(lang, "download"),
                      "softwareVersion": latest["version"], "dateModified": latest["date"], "publisher": owner, "screenshot": shots,
                      "featureList": [strip_tags(h) for h in re.findall(r"<h3>(.*?)</h3>", main)]})
        graph.append({"@type": "SoftwareSourceCode", "name": "Pocket Music", "codeRepository": REPO, "license": "https://opensource.org/licenses/MIT"})
    else:
        graph.append({"@type": "BreadcrumbList", "itemListElement": [
            {"@type": "ListItem", "position": i + 1, "name": n, "item": SITE + u} for i, (n, u) in enumerate(crumbs(page, pages))]})
    if slug == "download":
        for system, text in re.findall(r'<article class="system" id="(\w+)">(.*?)</article>', main, re.S):
            need, size = (strip_tags(re.search(rf'<(\w+) class="{c}">(.*?)</\1>', text, re.S).group(2)) for c in ("need", "size"))
            graph.append({**app, "operatingSystem": strip_tags(re.search(r"<h2.*?</h2>", text).group(0)), "softwareRequirements": need, "fileSize": size,
                          "downloadUrl": re.search(r'class="button big" href="([^"]+)"', text).group(1),
                          "softwareVersion": latest["version"] if system == "android" else desktop_version()})
    qas = re.findall(r'<details class="qa">\s*<summary>(.*?)</summary>\s*<div class="answer">(.*?)</div>\s*</details>', main, re.S)
    if qas:
        graph.append({"@type": "FAQPage", "mainEntity": [
            {"@type": "Question", "name": strip_tags(q), "acceptedAnswer": {"@type": "Answer", "text": strip_tags(a)}} for q, a in qas]})
    if page.get("kind") in ("guide", "feature"):
        about = {"@type": "TechArticle" if page["kind"] == "guide" else "WebPage", "name": page["h1"], "description": strip_tags(page["lead"]),
                 "inLanguage": lang, "url": full, "about": {"@type": "SoftwareApplication", "name": "Pocket Music", "url": home}}
        if page["kind"] == "guide":
            about["headline"] = page["h1"]
        if shots:
            about["image"] = shots
        graph.append(about)
    return json.dumps({"@context": "https://schema.org", "@graph": graph}, ensure_ascii=False).replace("</", "<\\/")


def strip_tags(s):
    return re.sub(r"\s+", " ", html.unescape(re.sub(r"<[^>]+>", " ", s))).strip()


def toc(body):
    heads = re.findall(r'<h2 id="([^"]+)">(.*?)</h2>', body)
    if len(heads) < 2:
        return ""
    return "".join(f'<li><a href="#{i}">{strip_tags(h)}</a></li>' for i, h in heads)


def add_ids(body):
    used = set(re.findall(r'<h2[^>]*\sid="([^"]+)"', body))

    def one(m):
        if "id=" in m.group(1):
            return m.group(0)
        text = strip_tags(m.group(2)).lower()
        slug = re.sub(r"[^\w]+", "-", text, flags=re.U).strip("-")[:48] or "part"
        while slug in used:
            slug += "-2"
        used.add(slug)
        return f'<h2 id="{slug}"{m.group(1)}>{m.group(2)}</h2>'

    return re.sub(r"<h2([^>]*)>(.*?)</h2>", one, body)


def page_head(page, pages):
    t = T[page["lang"]]
    way = crumbs(page, pages)
    links = "".join(f'<li><a href="{u}">{html.escape(n)}</a></li>' for n, u in way[:-1]) + f'<li aria-current="page">{html.escape(way[-1][0])}</li>'
    shot = img(page["shot"], page["shot_alt"], lead=True) if page.get("shot") else ""
    look = " with-window" if 'class="window"' in shot else " with-phone" if shot else ""
    return (f'<div class="page-head{look}"><div class="wrap"><div>'
            f'<header><nav class="crumbs" aria-labelledby="crumbs"><h2 class="unseen" id="crumbs">{t["crumbs"]}</h2><ol>{links}</ol></nav></header>'
            f'<h1>{html.escape(page.get("h1", page["title"]))}</h1><p class="lead">{page.get("lead", html.escape(page["description"]))}</p></div>{shot}</div></div>')


def render(page, pages, changelog):
    lang, slug, t = page["lang"], page["slug"], T[page["lang"]]
    other = "en" if lang == "ru" else "ru"
    kind = page.get("kind", "page")
    body = page["html"]
    if kind in ("guide", "feature"):
        items = toc(body)
        contents = f'<nav class="toc" aria-labelledby="contents"><h2 id="contents">{t["on_page"]}</h2><ol>{items}</ol></nav>'
        related = "".join(card(lang, s.strip(), pages) for s in page["related"].split(","))
        main = (page_head(page, pages) + f'<div class="wrap article-wrap">{contents}<div class="prose">{body}'
                f'<aside class="related" aria-labelledby="related"><h2 id="related">{t["related"]}</h2><div class="cards two">{related}</div></aside></div></div>')
    elif kind == "home":
        main = body
    else:
        main = page_head(page, pages) + f'<div class="wrap plain">{body}</div>'
    if kind not in ("home", "download"):
        main += (f'<aside class="final" aria-labelledby="final"><div class="wrap"><h2 id="final">{t["final"]}</h2>'
                 f'<p>{t["final_text"]}</p>{download_block(lang, changelog)}</div></aside>')
    full_url, alt_url = SITE + url(lang, slug), SITE + url(other, slug)
    title = page["title"] if "Pocket Music" in page["title"] else f'{page["title"]} | Pocket Music'

    def foot(name, label, links):
        items = "".join(f'<li><a href="{u}">{html.escape(n)}</a></li>' for n, u in links)
        return f'<nav aria-labelledby="foot-{name}"><h2 id="foot-{name}">{label}</h2><ul>{items}</ul></nav>'

    feet = (foot("features", t["features"], [(p["nav"], url(lang, p["slug"])) for p in children(lang, "features", pages)])
            + foot("guides", t["guides"], [(p["nav"], url(lang, p["slug"])) for p in children(lang, "guides", pages)] + [(t["faq"], url(lang, "faq"))])
            + foot("project", t["foot_project"], [(t["download"], url(lang, "download")), (t["changelog"], url(lang, "changelog")), (t["releases"], REPO + "/releases"),
                                                  (t["source"], REPO), (t["issues"], REPO + "/issues"), (t["license"], REPO + "/blob/main/LICENSE")]))
    content = f"""<body>
  <p class="skip"><a href="#main">{t["skip"]}</a></p>
  <header class="site-head">
    <div class="wrap">
      <p class="brand"><a href="{url(lang, "")}">Pocket Music</a></p>
      <nav class="nav" id="site-nav" aria-labelledby="menu"><h2 class="unseen" id="menu">{t["menu"]}</h2>{nav(lang, page, pages)}</nav>
      <p class="head-end"><a class="lang" href="{url(other, slug)}" hreflang="{other}" lang="{other}" title="{t["other_name"]}">{t["other_lang"]}</a>
        <a class="button small" href="{url(lang, "download")}" data-download>{t["download"]}</a>
        <button class="burger" type="button" aria-expanded="false" aria-controls="site-nav" aria-label="{t["menu"]}"></button></p>
    </div>
  </header>
  <main id="main">
{main}
  </main>
  <footer class="site-foot">
    <div class="wrap">
      <div class="cols">
        <div><p class="brand"><a href="{url(lang, "")}">Pocket Music</a></p><p>{t["foot_about"]}</p></div>
        {feet}
      </div>
      <p class="fine">{t["fine"]}</p>
    </div>
  </footer>
  <script>{script()}</script>
</body>
</html>
"""
    return f"""<!DOCTYPE html>
<html lang="{lang}">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{html.escape(title)}</title>
  <meta name="description" content="{html.escape(page["description"])}">
  <link rel="canonical" href="{full_url}">
  <link rel="alternate" hreflang="{lang}" href="{full_url}">
  <link rel="alternate" hreflang="{other}" href="{alt_url}">
  <link rel="alternate" hreflang="x-default" href="{SITE + url("en", slug)}">
  <link rel="alternate" type="application/atom+xml" title="Pocket Music releases" href="{SITE}{BASE}en/changelog/feed.xml">
  <meta property="og:type" content="{"website" if slug == "" else "article"}">
  <meta property="og:site_name" content="Pocket Music">
  <meta property="og:locale" content="{"ru_RU" if lang == "ru" else "en_US"}">
  <meta property="og:title" content="{html.escape(page["title"])}">
  <meta property="og:description" content="{html.escape(page["description"])}">
  <meta property="og:url" content="{full_url}">
  <meta property="og:image" content="{SITE + BASE}assets/social-preview.png">
  <meta property="og:image:width" content="1280">
  <meta property="og:image:height" content="640">
  <meta property="og:image:alt" content="{t["preview"]}">
  <meta name="twitter:card" content="summary_large_image">
  <meta name="theme-color" content="#0a0d10">
  <link rel="icon" href="{BASE}assets/icon.svg" type="image/svg+xml">
  <style>{styles(content)}</style>
  <noscript><style>@media(max-width:860px){{.site-head{{position:static}}.site-head .wrap{{height:auto;flex-wrap:wrap;gap:12px;padding-top:16px}}.nav{{display:block;position:static;order:1;flex-basis:100%;padding:0 0 12px}}.nav>ul{{flex-flow:row wrap}}.burger{{display:none}}}}</style></noscript>
  <script type="application/ld+json">{json_ld(page, pages, changelog, main)}</script>
</head>
{content}"""


# ---------- feeds and indexes ----------

def atom(changelog):
    entries = []
    for r in changelog[:30]:
        content = "".join(f'<h3>{s["kind"].title()}</h3><ul>' + "".join(f"<li>{inline_md(i)}</li>" for i in s["items"]) + "</ul>" for s in r["sections"])
        link = f'{SITE}{BASE}en/changelog/#{r["anchor"]}'
        entries.append(f"""  <entry>
    <title>Pocket Music {r["version"]}</title>
    <id>{link}</id>
    <link href="{link}"/>
    <updated>{r["date"]}T00:00:00Z</updated>
    <content type="html">{html.escape(content)}</content>
  </entry>""")
    return f"""<?xml version="1.0" encoding="utf-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <title>Pocket Music releases</title>
  <subtitle>New versions of Pocket Music, a free music player for Android, Linux and Windows</subtitle>
  <link href="{SITE}{BASE}en/changelog/"/>
  <link rel="self" href="{SITE}{BASE}en/changelog/feed.xml"/>
  <id>{SITE}{BASE}en/changelog/</id>
  <updated>{changelog[0]["date"]}T00:00:00Z</updated>
  <author><name>Pocket Music</name></author>
{chr(10).join(entries)}
</feed>
"""


def sitemap(pages, changelog):
    slugs = sorted({s for (_, s) in pages})
    out = ['<?xml version="1.0" encoding="UTF-8"?>',
           '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9" xmlns:xhtml="http://www.w3.org/1999/xhtml">']
    for slug in slugs:
        for lang in LANGS:
            if (lang, slug) not in pages:
                continue
            p = pages[(lang, slug)]
            lastmod = changelog[0]["date"] if p.get("kind") in ("changelog", "home") else p["date"]
            out.append(f"  <url>\n    <loc>{SITE}{url(lang, slug)}</loc>\n    <lastmod>{lastmod}</lastmod>")
            for l2 in LANGS:
                if (l2, slug) in pages:
                    out.append(f'    <xhtml:link rel="alternate" hreflang="{l2}" href="{SITE}{url(l2, slug)}"/>')
            out.append("  </url>")
    out.append("</urlset>")
    return "\n".join(out) + "\n"


def llms(pages, changelog):
    en = sorted((p for (l, _), p in pages.items() if l == "en"), key=lambda p: (p["slug"].count("/"), int(p.get("order", 50)), p["slug"]))
    lines = [
        "# Pocket Music", "",
        "> Pocket Music is a free, open source (MIT) music player for Android 14 and newer (arm64), 64-bit Linux and 64-bit Windows. It plays your "
        "own music files, searches and downloads music from YouTube Music, SoundCloud, Bandcamp and Soulseek, and makes recommendations (My Radio, "
        "mixes, new releases, weekly discoveries) from the listening history on your own devices. The phone and the computer sync directly in the "
        "local network, and each can control the music on the other. No ads, no subscription, no account, no server. Interface in English, German, Polish, Portuguese, Russian, Spanish and Turkish.", "",
        f"Latest version: {latest_phone(changelog)['version']} for Android ({latest_phone(changelog)['date']}), {desktop_version()} for Linux and Windows. "
        "The files are on GitHub releases, not in Google Play; the app updates itself from there.", "",
        "## Pages", "",
    ]
    for p in en:
        lines.append(f"- [{p['title']}]({SITE}{url('en', p['slug'])}): {p['description']}")
    lines += ["", "## Optional", "",
              f"- [Full text of the site in one file]({SITE}{BASE}llms-full.txt)",
              f"- [Download the latest APK for Android]({RELEASES})",
              f"- [Download the latest AppImage for Linux]({LINUX})",
              f"- [Download the latest installer for Windows]({WINDOWS})",
              f"- [Source code]({REPO})",
              f"- [Russian version of the site]({SITE}{BASE})", ""]
    return "\n".join(lines)


def llms_full(pages):
    en = sorted((p for (l, _), p in pages.items() if l == "en" and p.get("kind") != "changelog"),
                key=lambda p: (p["slug"].count("/"), int(p.get("order", 50)), p["slug"]))
    out = ["# Pocket Music: the full text of the website", ""]
    for p in en:
        out.append(f"## {p['title']}\n\nURL: {SITE}{url('en', p['slug'])}\n")
        text = re.sub(r"<(script|style)[^>]*>.*?</\1>", "", p["html"], flags=re.S)
        text = re.sub(r"<h[23][^>]*>(.*?)</h[23]>", lambda m: "\n### " + strip_tags(m.group(1)) + "\n", text, flags=re.S)
        text = re.sub(r"<li[^>]*>", "\n- ", text)
        text = re.sub(r"</t[hd]>\s*<t[hd][^>]*>", " | ", text)
        text = re.sub(r"<(p|div|section|article|details|summary|tr)[^>]*>", "\n", text)
        text = re.sub(r"<img[^>]*>", "", text)
        text = html.unescape(re.sub(r"<[^>]+>", "", text))
        text = re.sub(r"[ \t]+", " ", text)
        text = re.sub(r"\n\s*\n+", "\n\n", text).strip()
        out.append(text + "\n")
    return "\n".join(out)


# ---------- checks ----------

SECTIONING = {"article", "aside", "nav", "section"}
CONTAINERS = SECTIONING | {"body", "div", "footer", "header", "main", "ol", "ul"}
TEXT = {"a", "b", "code", "em", "small", "span", "strong", "time"}
VOID = {"br", "hr", "img", "input", "link", "meta"}


class Page(HTMLParser):
    """Reads a page: its links and anchors, and what is wrong with its headings, pictures and paragraphs."""

    def __init__(self, text):
        super().__init__()
        self.links, self.ids, self.faults = [], set(), []
        self._open, self._parts, self._last, self._alts, self._first = [], [], 0, set(), 0
        self.feed(text)
        self.close()
        if self._open:
            self.faults.append(f"not closed: {self._open}")

    def handle_starttag(self, tag, attrs):
        a, parent = dict(attrs), self._open[-1] if self._open else ""
        if "id" in a:
            if a["id"] in self.ids:
                self.faults.append(f'two elements have the id {a["id"]}')
            self.ids.add(a["id"])
        self.links += [a[k] for k in ("href", "src") if a.get(k)]
        self.links += [part.split()[0] for part in a.get("srcset", "").split(",") if part.strip()]
        if tag == "img":
            self._picture(a)
        if tag in TEXT and parent in CONTAINERS:
            self.faults.append(f"<{tag}> straight in <{parent}>, without a paragraph")
        if tag in VOID:
            return
        self._open.append(tag)
        if tag == "body" or tag in SECTIONING:
            self._parts.append([tag, 0])
        elif re.fullmatch(r"h[1-6]", tag):
            self._heading(int(tag[1]))

    def handle_endtag(self, tag):
        if not self._open or self._open[-1] != tag:
            self.faults.append(f"</{tag}> closes nothing")
            return
        self._open.pop()
        if tag == "body" or tag in SECTIONING:
            name, heads = self._parts.pop()
            if heads != 1:
                self.faults.append(f"<{name}> has {heads} headings of its own, it needs one")

    def handle_data(self, data):
        if data.strip() and self._open and self._open[-1] in CONTAINERS:
            self.faults.append(f"text straight in <{self._open[-1]}>, without a paragraph: {data.strip()[:40]}")

    def _heading(self, level):
        # A section one deeper has a heading one lower, so the body has the only h1.
        self._parts[-1][1] += 1
        if level != len(self._parts):
            self.faults.append(f"h{level} at the depth of h{len(self._parts)}")
        if self._last and level > self._last + 1:
            self.faults.append(f"h{level} right after h{self._last}")
        self._last = level

    def _picture(self, a):
        alt, name = a.get("alt", ""), a["src"].rsplit("/", 1)[-1]
        if not alt.strip() or len(alt) > LONGEST_ALT or alt in self._alts:
            self.faults.append(f"{name}: the alt has to be there, differ from the others and have at most {LONGEST_ALT} characters")
        self._alts.add(alt)
        if min(webp_size(os.path.join(DOCS, a["src"][len(BASE):]))) < LEAST_SIDE:
            self.faults.append(f"{name}: smaller than {LEAST_SIDE} on its short side")
        self._first += a.get("fetchpriority") == "high"
        if self._first > 1:
            self.faults.append("more than one picture is to be loaded first")


def check(outputs):
    ids = {}
    for path, text in outputs.items():
        if path.endswith(".html"):
            p = Page(text)
            ids[path] = (p.ids, p.links)
            problems.extend(f"{path}: {fault}" for fault in dict.fromkeys(p.faults))
    for path, (_, links) in ids.items():
        for link in links:
            if link.startswith(BASE):
                target, _, frag = link.split("?")[0].partition("#")
                rel = target[len(BASE):]
                file = os.path.join(rel, "index.html") if rel.endswith("/") or rel == "" else rel
                if file not in outputs and not os.path.exists(os.path.join(DOCS, file)):
                    problems.append(f"{path}: broken link {link}")
                elif frag and file in ids and frag not in ids[file][0]:
                    problems.append(f"{path}: missing anchor {link}")
            elif link.startswith("#") and len(link) > 1 and link[1:] not in ids[path][0]:
                problems.append(f"{path}: missing anchor {link}")


def check_text(page):
    text = re.sub(r"<script.*?</script>", "", page["body"], flags=re.S)
    for ch, name in FORBIDDEN.items():
        if ch in text or ch in page.get("title", "") or ch in page.get("description", ""):
            problems.append(f'{page["source"]}: {name} ({ch!r})')
    if len(page.get("description", "")) > 170:
        problems.append(f'{page["source"]}: description is {len(page["description"])} characters, keep it under 170')


def main():
    only_check = "--check" in sys.argv
    changelog = read_changelog()
    pages = read_pages()
    for p in pages.values():
        check_text(p)
        if (("en" if p["lang"] == "ru" else "ru"), p["slug"]) not in pages:
            problems.append(f'{p["source"]}: no such page in the other language')
    for lang in LANGS:
        pages[(lang, "changelog")] = {
            "lang": lang, "slug": "changelog", "kind": "changelog", "title": T[lang]["changelog_title"], "nav": T[lang]["changelog"],
            "description": T[lang]["changelog_desc"], "body": "", "source": "CHANGELOG.md", "date": changelog[0]["date"],
            "lead": html.escape(T[lang]["changelog_desc"]) + f' <a href="{SITE}{BASE}en/changelog/feed.xml">{T[lang]["feed"]}</a>',
        }
    for p in pages.values():
        p["html"] = changelog_body(p["lang"], changelog) if p.get("kind") == "changelog" else expand(p["body"], p, pages, changelog)
    outputs = {}
    for (lang, slug), p in pages.items():
        rel = os.path.join("" if lang == "ru" else "en", slug, "index.html").lstrip("/")
        outputs[rel] = render(p, pages, changelog)
    outputs["en/changelog/feed.xml"] = atom(changelog)
    outputs["sitemap.xml"] = sitemap(pages, changelog)
    outputs["llms.txt"] = llms(pages, changelog)
    outputs["llms-full.txt"] = llms_full(pages)
    check(outputs)
    for rel, text in outputs.items():
        visible = html.unescape(re.sub(r"<(script|style)[^>]*>.*?</\1>", "", text, flags=re.S))
        if rel.endswith(".html") or rel.endswith(".txt"):
            for ch, name in FORBIDDEN.items():
                if ch in visible:
                    problems.append(f"{rel}: {name} ({ch!r}) in the rendered page")
    with open(os.path.join(DOCS, "assets", "site.js"), encoding="utf-8") as f:
        code = f.read()
    problems.extend(f"site.js: no {link}" for link in (LINUX, WINDOWS) if link not in code)
    for msg in dict.fromkeys(problems):
        print("problem:", msg)
    if only_check or problems:
        sys.exit(1 if problems else 0)
    for rel, text in outputs.items():
        path = os.path.join(DOCS, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
    print(f"{len(outputs)} files written to docs/")


if __name__ == "__main__":
    main()
