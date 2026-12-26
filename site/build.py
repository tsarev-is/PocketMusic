#!/usr/bin/env python3
"""Builds the website of Pocket Music into docs/ (served by GitHub Pages).

Usage: python3 site/build.py [--check]

Sources: site/content/<lang>/<slug>.html, each with a header comment of "key: value" lines, and CHANGELOG.md.
Output: docs/<slug>/index.html (Russian), docs/en/<slug>/index.html (English), the changelog pages and its Atom feed,
sitemap.xml, llms.txt and llms-full.txt. docs/t/ (the share page), docs/404.html and docs/assets/ are left as they are.
With --check nothing is written: the build only reports problems (broken links, forbidden characters).
"""
import datetime as dt
import hashlib
import html
import json
import os
import re
import subprocess
import sys
from html.parser import HTMLParser

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CONTENT = os.path.join(ROOT, "site", "content")
DOCS = os.path.join(ROOT, "docs")
SITE = "https://tsarev-is.github.io"
BASE = "/PocketMusic/"
REPO = "https://github.com/tsarev-is/PocketMusic"
RELEASES = REPO + "/releases/latest"
LANGS = ("ru", "en")
# Marks that make a text look machine-written; the owner does not want them in the texts of the site.
FORBIDDEN = {"—": "em dash", "–": "en dash", "→": "arrow", "←": "arrow", "✓": "check mark",
             "✔": "check mark", "…": "ellipsis"}

T = {
    "ru": {
        "home": "Главная", "features": "Возможности", "guides": "Руководства", "faq": "Вопросы", "changelog": "Что нового",
        "download": "Скачать APK", "download_short": "Скачать", "skip": "Перейти к содержимому", "menu": "Меню",
        "on_page": "На странице", "related": "Читайте также", "version": "Версия", "updated": "Обновлено",
        "foot_about": "Бесплатный музыкальный плеер для Android с открытым кодом. Без рекламы, подписок и слежки.",
        "foot_app": "Приложение", "foot_help": "Помощь", "foot_project": "Проект", "source": "Исходный код",
        "releases": "Все выпуски", "license": "Лицензия MIT", "issues": "Сообщить об ошибке",
        "fine": "Pocket Music не связан с YouTube, Spotify, SoundCloud, Bandcamp и Soulseek. Названия сервисов принадлежат их владельцам.",
        "req": "Android 14 и новее, arm64", "changelog_note": "Список изменений ведётся на английском, как в репозитории.",
        "changelog_title": "Что нового в Pocket Music", "changelog_desc": "Все выпуски Pocket Music: новые возможности, изменения и исправления по версиям.",
        "feed": "Лента выпусков (Atom)", "added": "Добавлено", "changed": "Изменено", "fixed": "Исправлено", "removed": "Удалено",
        "other_lang": "EN", "other_name": "English", "date_fmt": "{d} {m} {y}",
        "months": ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"],
    },
    "en": {
        "home": "Home", "features": "Features", "guides": "Guides", "faq": "FAQ", "changelog": "What's new",
        "download": "Download APK", "download_short": "Download", "skip": "Skip to content", "menu": "Menu",
        "on_page": "On this page", "related": "Read next", "version": "Version", "updated": "Updated",
        "foot_about": "A free, open source music player for Android. No ads, no subscription, no tracking.",
        "foot_app": "App", "foot_help": "Help", "foot_project": "Project", "source": "Source code",
        "releases": "All releases", "license": "MIT license", "issues": "Report a problem",
        "fine": "Pocket Music is not affiliated with YouTube, Spotify, SoundCloud, Bandcamp or Soulseek. Service names belong to their owners.",
        "req": "Android 14 or newer, arm64", "changelog_note": "",
        "changelog_title": "What's new in Pocket Music", "changelog_desc": "Every release of Pocket Music: new features, changes and fixes by version.",
        "feed": "Release feed (Atom)", "added": "Added", "changed": "Changed", "fixed": "Fixed", "removed": "Removed",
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
    "github": '<path d="M9 19c-4 1.3-4-2-6-2.5M15 21v-3.5c0-1 .1-1.4-.5-2 2.8-.3 5.5-1.4 5.5-6a4.6 4.6 0 0 0-1.3-3.2 4.3 4.3 0 0 0-.1-3.2s-1-.3-3.4 1.3a11.6 11.6 0 0 0-6.2 0C6.6 2.8 5.6 3.1 5.6 3.1a4.3 4.3 0 0 0-.1 3.2A4.6 4.6 0 0 0 4.2 9.5c0 4.6 2.7 5.7 5.5 6-.6.6-.6 1.2-.5 2V21"/>',
}

SHOT_SIZE = (540, 1200)


def icon(name, cls=""):
    return (f'<svg class="{cls}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" '
            f'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">{ICONS[name]}</svg>')


def asset(path):
    """Root-relative URL of an asset with ?v= of its content, so browsers take a changed file at once."""
    with open(os.path.join(DOCS, "assets", path), "rb") as f:
        return f"{BASE}assets/{path}?v={hashlib.sha1(f.read()).hexdigest()[:8]}"


def git_date(path):
    try:
        out = subprocess.run(["git", "log", "-1", "--format=%cs", "--", path], cwd=ROOT, capture_output=True, text=True).stdout.strip()
    except OSError:
        out = ""
    return out or dt.date.today().isoformat()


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
                meta["date"] = git_date(path)
                pages[(lang, slug)] = meta
    return pages


def expand(body, page, pages, changelog):
    lang = page["lang"]

    def shot(m):
        name, alt = (m.group(1).split("|", 1) + [""])[:2]
        cls = ' class="' + m.group(2) + '"' if m.group(2) else ""
        return (f'<img{cls} src="{BASE}assets/shots/{name}.webp" width="{SHOT_SIZE[0]}" height="{SHOT_SIZE[1]}" '
                f'alt="{html.escape(alt)}" loading="lazy" decoding="async">')

    body = re.sub(r"\{\{shot:([^}]+?)\}\}(?:\{\.([\w-]+)\})?", shot, body)
    body = re.sub(r"\{\{icon:(\w+)\}\}", lambda m: icon(m.group(1)), body)
    body = body.replace('<div class="table-wrap">', '<div class="table-wrap" tabindex="0">')
    latest = latest_phone(changelog)
    body = body.replace("{{version}}", latest["version"])
    body = body.replace("{{version_date}}", human_date(latest["date"], lang))
    body = body.replace("{{download}}", download_block(lang, changelog))
    body = re.sub(r"\{\{changes:(\d+)\}\}", lambda m: changes_teaser(lang, changelog, int(m.group(1))), body)
    if "{{children}}" in body:
        kids = sorted((p for (l, s), p in pages.items() if l == lang and s.startswith(page["slug"] + "/")), key=lambda p: int(p.get("order", 99)))
        go = "Читать" if lang == "ru" else "Read"
        cards = "".join(f'<a class="card" href="{url(lang, p["slug"])}"><span class="icon">{icon(p.get("icon", "spark"))}</span>'
                        f'<h2>{html.escape(p["nav"])}</h2><p>{html.escape(p.get("blurb", p["description"]))}</p><span class="go">{go}</span></a>'
                        for p in kids)
        body = body.replace("{{children}}", f'<div class="cards">{cards}</div>')
    def local(m):
        target, _, frag = m.group(1).partition("#")
        return f'href="{url(lang, target.rstrip("/"))}{"#" + frag if frag else ""}"'

    body = re.sub(r'href="@/([^"]*)"', local, body)
    body = body.replace('href="@download"', f'href="{RELEASES}" data-download')
    return body


def download_block(lang, changelog):
    t, latest = T[lang], latest_phone(changelog)
    return (f'<div class="cta"><a class="button" href="{RELEASES}" data-download>{icon("download")}{t["download"]}</a>'
            f'<a class="button quiet" href="{url(lang, "guides/install")}">{"Как установить" if lang == "ru" else "How to install"}</a>'
            f'<span class="meta" data-download-meta>{t["version"]} {latest["version"]} · {human_date(latest["date"], lang)} · {t["req"]}</span></div>')


def changes_teaser(lang, changelog, count):
    t, out = T[lang], []
    for r in changelog[:count]:
        if lang == "ru":
            # The changelog is written in English; the Russian page names what kind of changes a release brings instead.
            lis = "".join(f'<li>{t.get(s["kind"], s["kind"])}: {len(s["items"])}</li>' for s in r["sections"] if s["items"])
        else:
            items = [i for s in r["sections"] if s["kind"] in ("added", "changed") for i in s["items"]][:2]
            if not items:
                items = [i for s in r["sections"] for i in s["items"]][:2]
            lis = "".join(f"<li>{inline_md(first_sentence(i))}</li>" for i in items)
        out.append(f'<a class="card" href="{url(lang, "changelog")}#{r["anchor"]}"><h3>{t["version"]} {r["version"]}</h3>'
                   f'<p class="meta">{human_date(r["date"], lang)}</p><ul class="ticks" style="margin-top:10px">{lis}</ul></a>')
    return '<div class="cards">' + "".join(out) + "</div>"


def first_sentence(text):
    m = re.match(r"(.+?[.!?])(\s|$)", text)
    return m.group(1) if m else text


def changelog_body(lang, changelog):
    t = T[lang]
    parts = []
    if t["changelog_note"]:
        parts.append(f'<p class="note">{t["changelog_note"]}</p>')
    for r in changelog:
        secs = ""
        for s in r["sections"]:
            label = t.get(s["kind"], s["kind"].title())
            secs += f'<h3 class="{s["kind"]}">{label}</h3><ul>' + "".join(f"<li>{inline_md(i)}</li>" for i in s["items"]) + "</ul>"
        en = ' lang="en"' if lang != "en" else ""
        parts.append(f'<article class="release" id="{r["anchor"]}"{en}><h2>{t["version"]} {r["version"]} '
                     f'<time datetime="{r["date"]}">{human_date(r["date"], lang)}</time></h2>{secs}</article>')
    return "\n".join(parts)


# ---------- layout ----------

def nav(lang, page, pages):
    t = T[lang]
    feats = sorted((p for (l, s), p in pages.items() if l == lang and s.startswith("features/")), key=lambda p: int(p.get("order", 99)))
    guides = sorted((p for (l, s), p in pages.items() if l == lang and s.startswith("guides/")), key=lambda p: int(p.get("order", 99)))

    def menu(label, items, hub):
        cur = ' aria-current="page"' if page["slug"].startswith(hub) else ""
        links = "".join(f'<a href="{url(lang, p["slug"])}"{' aria-current="page"' if p["slug"] == page["slug"] else ""}>{html.escape(p["nav"])}<small>{html.escape(p.get("blurb", ""))}</small></a>' for p in items)
        links += f'<a href="{url(lang, hub)}"><b>{"Все" if lang == "ru" else "All"} {label.lower()}</b></a>'
        return f'<details><summary{cur}>{label}</summary><div class="menu">{links}</div></details>'

    def link(slug, label):
        cur = ' aria-current="page"' if page["slug"] == slug else ""
        return f'<a href="{url(lang, slug)}"{cur}>{label}</a>'

    return (menu(t["features"], feats, "features") + menu(t["guides"], guides, "guides")
            + link("faq", t["faq"]) + link("changelog", t["changelog"]))


def json_ld(page, pages, changelog):
    lang, slug = page["lang"], page["slug"]
    full = SITE + url(lang, slug)
    graph = []
    if slug == "":
        graph.append({
            "@type": "SoftwareApplication", "name": "Pocket Music", "operatingSystem": "Android 14 or newer",
            "applicationCategory": "MultimediaApplication", "applicationSubCategory": "Music player",
            "description": page["description"], "url": full, "downloadUrl": RELEASES, "softwareVersion": latest_phone(changelog)["version"],
            "datePublished": changelog[-1]["date"], "dateModified": changelog[0]["date"], "license": "https://opensource.org/licenses/MIT",
            "isAccessibleForFree": True, "offers": {"@type": "Offer", "price": "0", "priceCurrency": "USD"},
            "inLanguage": ["en", "ru"], "image": SITE + BASE + "assets/social-preview.png",
            "screenshot": [SITE + BASE + f"assets/shots/{n}.webp" for n in ("home", "player", "search", "artist")],
            "author": {"@type": "Person", "name": "Ivan Tsarev", "url": "https://github.com/tsarev-is"},
        })
        graph.append({"@type": "SoftwareSourceCode", "name": "Pocket Music", "codeRepository": REPO, "license": "https://opensource.org/licenses/MIT",
                      "programmingLanguage": ["C#", "Rust"], "runtimePlatform": "Android"})
        graph.append({"@type": "WebSite", "name": "Pocket Music", "url": SITE + url(lang, ""), "inLanguage": lang})
    if slug:
        crumbs = [(T[lang]["home"], url(lang, ""))]
        parts = slug.split("/")
        for i in range(1, len(parts)):
            hub = "/".join(parts[:i])
            if (lang, hub) in pages:
                crumbs.append((pages[(lang, hub)]["nav"], url(lang, hub)))
        crumbs.append((page.get("nav", page["title"]), url(lang, slug)))
        graph.append({"@type": "BreadcrumbList", "itemListElement": [
            {"@type": "ListItem", "position": i + 1, "name": n, "item": SITE + u} for i, (n, u) in enumerate(crumbs)]})
    kind = page.get("kind", "page")
    if kind == "faq" or "<details class=\"qa\"" in page["body"]:
        qas = re.findall(r'<details class="qa"[^>]*>\s*<summary>(.*?)</summary>\s*<div class="answer">(.*?)</div>\s*</details>', page["html"], re.S)
        if qas:
            graph.append({"@type": "FAQPage", "mainEntity": [
                {"@type": "Question", "name": strip_tags(q), "acceptedAnswer": {"@type": "Answer", "text": strip_tags(a)}} for q, a in qas]})
    if kind in ("guide", "feature"):
        graph.append({"@type": "TechArticle" if kind == "guide" else "WebPage", "headline": page["title"], "description": page["description"],
                      "inLanguage": lang, "dateModified": page["date"], "url": full,
                      "about": {"@type": "SoftwareApplication", "name": "Pocket Music"}})
    return json.dumps({"@context": "https://schema.org", "@graph": graph}, ensure_ascii=False)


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
    lang, slug, t = page["lang"], page["slug"], T[page["lang"]]
    crumbs = [f'<li><a href="{url(lang, "")}">{t["home"]}</a></li>']
    parts = slug.split("/")
    for i in range(1, len(parts)):
        hub = "/".join(parts[:i])
        if (lang, hub) in pages:
            crumbs.append(f'<li><a href="{url(lang, hub)}">{html.escape(pages[(lang, hub)]["nav"])}</a></li>')
    crumbs.append(f'<li aria-current="page">{html.escape(page.get("nav", page["title"]))}</li>')
    shot = page.get("shot")
    eyebrow = f'<span class="eyebrow">{html.escape(page["eyebrow"])}</span>' if page.get("eyebrow") else ""
    shot_html = (f'<img class="shot" src="{BASE}assets/shots/{shot}.webp" width="{SHOT_SIZE[0]}" height="{SHOT_SIZE[1]}" '
                 f'alt="{html.escape(page.get("shot_alt", ""))}" fetchpriority="high">') if shot else ""
    return (f'<header class="page-head{" with-shot" if shot else ""}"><div class="wrap"><div>'
            f'<ol class="crumbs">{"".join(crumbs)}</ol>{eyebrow}<h1>{page["h1"] if page.get("h1") else html.escape(page["title"])}</h1>'
            f'<p class="lead">{page.get("lead", html.escape(page["description"]))}</p></div>{shot_html}</div></header>')


def render(page, pages, changelog):
    lang, slug, t = page["lang"], page["slug"], T[page["lang"]]
    other = "en" if lang == "ru" else "ru"
    kind = page.get("kind", "page")
    body = page["html"]
    if kind in ("guide", "feature", "article"):
        body = add_ids(body)
        items = toc(body)
        aside = f'<nav class="toc" aria-label="{t["on_page"]}"><b>{t["on_page"]}</b><ol>{items}</ol></nav>' if items else "<div></div>"
        rel = page.get("related", "")
        related = ""
        if rel:
            cards = ""
            for s in [x.strip() for x in rel.split(",") if x.strip()]:
                p = pages[(lang, s)]
                cards += f'<a class="card" href="{url(lang, s)}"><h3>{html.escape(p["nav"])}</h3><p>{html.escape(p.get("blurb", p["description"]))}</p></a>'
            related = f'<aside class="related"><h2>{t["related"]}</h2><div class="cards two">{cards}</div></aside>'
        main = page_head(page, pages) + f'<div class="wrap article-wrap">{aside}<article class="prose">{body}{related}</article></div>'
    elif kind in ("hub", "faq", "changelog"):
        main = page_head(page, pages) + f'<div class="wrap" style="padding-top:40px;padding-bottom:64px">{body}</div>'
    else:
        main = body
    final = ""
    if kind != "home":
        final = (f'<section class="final"><div class="wrap"><h2>{"Попробуйте Pocket Music" if lang == "ru" else "Try Pocket Music"}</h2>'
                 f'<p>{"Бесплатно, без рекламы и регистрации в облачных сервисах. Установка займёт пару минут." if lang == "ru" else "Free, with no ads and no cloud account. Installing takes a couple of minutes."}</p>'
                 f'{download_block(lang, changelog)}</div></section>')
    full_url = SITE + url(lang, slug)
    alt_url = SITE + url(other, slug) if (other, slug) in pages or kind == "changelog" else None
    alternates = f'<link rel="alternate" hreflang="{lang}" href="{full_url}">'
    if alt_url:
        alternates += f'\n  <link rel="alternate" hreflang="{other}" href="{alt_url}">'
    xdefault = SITE + url("en", slug) if alt_url or lang == "en" else full_url
    alternates += f'\n  <link rel="alternate" hreflang="x-default" href="{xdefault}">'
    lang_link = url(other, slug) if alt_url else url(other, "")
    title = page["title"] if "Pocket Music" in page["title"] else f'{page["title"]} | Pocket Music'
    image = SITE + BASE + "assets/social-preview.png"
    feed = f'\n  <link rel="alternate" type="application/atom+xml" title="Pocket Music releases" href="{SITE}{BASE}en/changelog/feed.xml">'
    foot_feats = "".join(f'<li><a href="{url(lang, p["slug"])}">{html.escape(p["nav"])}</a></li>' for p in sorted(
        (p for (l, s), p in pages.items() if l == lang and s.startswith("features/")), key=lambda p: int(p.get("order", 99))))
    foot_guides = "".join(f'<li><a href="{url(lang, p["slug"])}">{html.escape(p["nav"])}</a></li>' for p in sorted(
        (p for (l, s), p in pages.items() if l == lang and s.startswith("guides/")), key=lambda p: int(p.get("order", 99))))
    return f"""<!DOCTYPE html>
<html lang="{lang}">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{html.escape(title)}</title>
  <meta name="description" content="{html.escape(page["description"])}">
  <link rel="canonical" href="{full_url}">
  {alternates}{feed}
  <meta property="og:type" content="{"website" if slug == "" else "article"}">
  <meta property="og:site_name" content="Pocket Music">
  <meta property="og:locale" content="{"ru_RU" if lang == "ru" else "en_US"}">
  <meta property="og:title" content="{html.escape(page["title"])}">
  <meta property="og:description" content="{html.escape(page["description"])}">
  <meta property="og:url" content="{full_url}">
  <meta property="og:image" content="{image}">
  <meta property="og:image:width" content="1280">
  <meta property="og:image:height" content="640">
  <meta property="og:image:alt" content="{"Pocket Music: главная, плеер и поиск на экранах телефонов" if lang == "ru" else "Pocket Music: Home, the player and search on phone screens"}">
  <meta name="twitter:card" content="summary_large_image">
  <meta name="theme-color" content="#0a0d10">
  <link rel="icon" href="{BASE}assets/icon.svg" type="image/svg+xml">
  <link rel="stylesheet" href="{asset("site.css")}">
  <script type="application/ld+json">{json_ld(page, pages, changelog)}</script>
</head>
<body>
  <a class="skip" href="#main">{t["skip"]}</a>
  <header class="site-head">
    <div class="wrap">
      <a class="brand" href="{url(lang, "")}"><img src="{BASE}assets/icon.svg" width="34" height="34" alt="">Pocket Music</a>
      <nav class="nav" id="site-nav" aria-label="{t["menu"]}">{nav(lang, page, pages)}</nav>
      <div class="head-end">
        <a class="lang" href="{lang_link}" hreflang="{other}" lang="{other}" title="{t["other_name"]}">{t["other_lang"]}</a>
        <a class="button small" href="{RELEASES}" data-download>{t["download_short"]}</a>
        <button class="burger" type="button" aria-expanded="false" aria-controls="site-nav" aria-label="{t["menu"]}"><svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true"><path d="M4 7h16M4 12h16M4 17h16"/></svg></button>
      </div>
    </div>
  </header>
  <main id="main">
{main}
{final}
  </main>
  <footer class="site-foot">
    <div class="wrap">
      <div class="cols">
        <div><a class="brand" href="{url(lang, "")}"><img src="{BASE}assets/icon.svg" width="34" height="34" alt="">Pocket Music</a><p>{t["foot_about"]}</p></div>
        <div><h2>{t["features"]}</h2><ul>{foot_feats}</ul></div>
        <div><h2>{t["guides"]}</h2><ul>{foot_guides}<li><a href="{url(lang, "faq")}">{t["faq"]}</a></li></ul></div>
        <div><h2>{t["foot_project"]}</h2><ul><li><a href="{url(lang, "changelog")}">{t["changelog"]}</a></li><li><a href="{REPO}/releases">{t["releases"]}</a></li><li><a href="{REPO}">{t["source"]}</a></li><li><a href="{REPO}/issues">{t["issues"]}</a></li><li><a href="{REPO}/blob/main/LICENSE">{t["license"]}</a></li></ul></div>
      </div>
      <p class="fine">{t["fine"]}</p>
    </div>
  </footer>
  <script src="{asset("site.js")}" defer></script>
</body>
</html>
"""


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
  <subtitle>New versions of Pocket Music, a free music player for Android</subtitle>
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
        "> Pocket Music is a free, open source (MIT) music player for Android 14 and newer (arm64). It plays the music files kept on the "
        "phone, searches and downloads music from YouTube Music, SoundCloud, Bandcamp and Soulseek, and makes recommendations (My Radio, "
        "mixes, new releases, weekly discoveries) from the listening history on the phone itself. No ads, no subscription, no server of "
        "its own. Interface in English and Russian.", "",
        f"Latest version: {latest_phone(changelog)['version']} ({latest_phone(changelog)['date']}). Installed from an APK on GitHub releases, not from Google Play; "
        "it updates itself from the releases.", "",
        "## Pages", "",
    ]
    for p in en:
        lines.append(f"- [{p['title']}]({SITE}{url('en', p['slug'])}): {p['description']}")
    lines += ["", "## Optional", "",
              f"- [Full text of the site in one file]({SITE}{BASE}llms-full.txt)",
              f"- [Download the latest APK]({RELEASES})",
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
        text = re.sub(r"<(p|div|section|details|summary|tr|figure)[^>]*>", "\n", text)
        text = re.sub(r"<img[^>]*>", "", text)
        text = html.unescape(re.sub(r"<[^>]+>", "", text))
        text = re.sub(r"[ \t]+", " ", text)
        text = re.sub(r"\n\s*\n+", "\n\n", text).strip()
        out.append(text + "\n")
    return "\n".join(out)


# ---------- checks ----------

class Links(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links, self.ids = [], set()

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        if "id" in a:
            self.ids.add(a["id"])
        for k in ("href", "src"):
            if a.get(k):
                self.links.append(a[k])


def check(outputs):
    problems = []
    ids = {}
    for path, text in outputs.items():
        if path.endswith(".html"):
            p = Links()
            p.feed(text)
            ids[path] = (p.ids, p.links)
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
    return problems


def check_text(page):
    problems = []
    text = re.sub(r"<script.*?</script>", "", page["body"], flags=re.S)
    for ch, name in FORBIDDEN.items():
        if ch in text or ch in page.get("title", "") or ch in page.get("description", ""):
            problems.append(f'{page["source"]}: {name} ({ch!r})')
    if len(page.get("description", "")) > 170:
        problems.append(f'{page["source"]}: description is {len(page["description"])} characters, keep it under 170')
    return problems


def main():
    only_check = "--check" in sys.argv
    changelog = read_changelog()
    pages = read_pages()
    problems = []
    for p in pages.values():
        problems += check_text(p)
    for lang in LANGS:
        pages[(lang, "changelog")] = {
            "lang": lang, "slug": "changelog", "kind": "changelog", "title": T[lang]["changelog_title"], "nav": T[lang]["changelog"],
            "description": T[lang]["changelog_desc"], "body": "", "source": "CHANGELOG.md", "date": changelog[0]["date"],
            "lead": T[lang]["changelog_desc"] + f' <a href="{SITE}{BASE}en/changelog/feed.xml">{T[lang]["feed"]}</a>',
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
    problems += check(outputs)
    for rel, text in outputs.items():
        visible = html.unescape(re.sub(r"<(script|style)[^>]*>.*?</\1>", "", text, flags=re.S))
        if rel.endswith(".html") or rel.endswith(".txt"):
            for ch, name in FORBIDDEN.items():
                if ch in visible:
                    problems.append(f"{rel}: {name} ({ch!r}) in the rendered page")
    for msg in problems:
        print("problem:", msg)
    if only_check or problems:
        sys.exit(1 if problems else 0)
    for rel, text in outputs.items():
        path = os.path.join(DOCS, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
    print(f"{len(outputs)} files written to docs/, {len(problems)} problems")
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
