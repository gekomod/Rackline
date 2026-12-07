"""Sprawdza statyczną stronę rackline.pl: linki wewnętrzne, pary PL/EN, wspólny nagłówek i stopkę.

Uruchomienie: python -I tools/site_check.py [katalog]   (kod 0 = OK)
"""
import os
import sys
from html.parser import HTMLParser

SKIP = {"docs", "src", "tests", "tools", "installer", "packaging", "artifacts", ".git", ".superpowers", "assets"}
VOID = {"area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"}


class Page(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.refs, self.empty, self.has = [], 0, set()
        self.stack = []          # [tag, lang, children-langs]
        self.pairs = []          # błędy par PL/EN

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        for k in ("href", "src"):
            if k in a:
                v = a[k] or ""
                if not v.strip():
                    self.empty += 1
                elif v.startswith("/") and not v.startswith("//"):
                    self.refs.append(v)
        if tag == "link" and a.get("href") == "/assets/site.css":
            self.has.add("css")
        if tag == "script" and a.get("src") == "/assets/site.js" and "defer" in a:
            self.has.add("js")
        cls = (a.get("class") or "").split()
        if tag == "header" and "site-head" in cls:
            self.has.add("head")
        if tag == "footer" and "site-foot" in cls:
            self.has.add("foot")
        lang = a.get("data-lang") if tag != "html" else None
        if self.stack:
            self.stack[-1][2].append(lang)
        if tag not in VOID:
            self.stack.append([tag, lang, [], self.getpos()[0]])

    def handle_endtag(self, tag):
        while self.stack:
            t, lang, kids, line = self.stack.pop()
            self.check(kids, line)
            if t == tag:
                break

    def check(self, kids, line):
        for i, k in enumerate(kids):
            if k == "pl" and (i + 1 >= len(kids) or kids[i + 1] != "en"):
                self.pairs.append(f"wiersz ~{line}: data-lang=pl bez następnego data-lang=en")
            if k == "en" and (i == 0 or kids[i - 1] != "pl"):
                self.pairs.append(f"wiersz ~{line}: data-lang=en bez poprzedniego data-lang=pl")


def target_exists(root, ref):
    path = ref.split("#")[0].split("?")[0]
    full = os.path.join(root, path.lstrip("/").replace("/", os.sep))
    if path.endswith("/"):
        return os.path.isfile(os.path.join(full, "index.html"))
    return os.path.isfile(full)


def pages(root):
    for d, dirs, files in os.walk(root):
        rel = os.path.relpath(d, root)
        if rel != "." and rel.split(os.sep)[0] in SKIP:
            dirs[:] = []
            continue
        for f in files:
            if f.endswith(".html"):
                yield os.path.join(d, f)


def main(root):
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    errors = []
    if not os.path.isfile(os.path.join(root, "404.html")):
        errors.append("brak 404.html")
    for path in sorted(pages(root)):
        name = os.path.relpath(path, root)
        p = Page()
        with open(path, encoding="utf-8") as fh:
            p.feed(fh.read())
        while p.stack:
            t, lang, kids, line = p.stack.pop()
            p.check(kids, line)
        for need, what in (("css", "<link href=/assets/site.css>"), ("js", "<script src=/assets/site.js defer>"),
                           ("head", "<header class=site-head>"), ("foot", "<footer class=site-foot>")):
            if need not in p.has:
                errors.append(f"{name}: brak {what}")
        if p.empty:
            errors.append(f"{name}: {p.empty} pustych href/src")
        for ref in sorted(set(p.refs)):
            if not target_exists(root, ref):
                errors.append(f"{name}: link do nieistniejącego {ref}")
        errors += [f"{name}: {e}" for e in p.pairs]
    for e in errors:
        print(e)
    print("OK" if not errors else f"{len(errors)} błędów")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1] if len(sys.argv) > 1 else "."))
