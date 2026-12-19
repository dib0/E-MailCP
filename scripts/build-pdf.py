"""Creates the PDF versions of the user guide and the installation guide from their Markdown source.

Usage: pip install markdown playwright && playwright install chromium && python scripts/build-pdf.py
"""
import pathlib
import re
import tempfile

import markdown
from playwright.sync_api import sync_playwright

DOCS = pathlib.Path(__file__).resolve().parent.parent / "docs"
GUIDES = ("user-guide", "installation")

STYLE = """
@page { size: A4; margin: 20mm 18mm 20mm 18mm; }
body { font: 10.5pt/1.5 "Segoe UI", system-ui, sans-serif; color: #1b2626; }
h1 { font-size: 24pt; line-height: 1.2; margin: 0 0 14pt; padding-bottom: 8pt; border-bottom: 2pt solid #0f766e; }
h1 small { display: block; font-size: 12pt; font-weight: 400; color: #0f766e; }
h2 { font-size: 15pt; margin: 20pt 0 6pt; color: #0f766e; }
h3 { font-size: 12pt; margin: 14pt 0 4pt; }
h2, h3 { break-after: avoid; }
p, li { orphans: 3; widows: 3; }
img { display: block; max-width: 100%; max-height: 120mm; margin: 8pt auto; border: 0.5pt solid #d8e0e0; border-radius: 4pt; break-inside: avoid; }
img[src$="login.png"] { max-height: 60mm; }
p:has(+ p > img) { break-after: avoid; }
table { width: 100%; border-collapse: collapse; margin: 8pt 0 12pt; font-size: 9.5pt; }
th, td { text-align: left; vertical-align: top; padding: 4pt 6pt; border-bottom: 0.5pt solid #d8e0e0; }
th { border-bottom: 1pt solid #0f766e; }
tr, pre { break-inside: avoid; }
thead { display: table-header-group; }
code { font: 9pt Consolas, monospace; background: #eef3f3; padding: 1pt 3pt; border-radius: 2pt; overflow-wrap: anywhere; }
pre { background: #eef3f3; padding: 8pt; border-radius: 4pt; white-space: pre-wrap; }
pre code { background: none; padding: 0; }
a { color: #0f766e; }
"""

FOOTER = (
    '<div style="font: 8px Segoe UI, sans-serif; color: #566565; width: 100%; padding: 0 18mm; '
    'display: flex; justify-content: space-between;"><span>E-MailCP</span>'
    '<span><span class="pageNumber"></span> / <span class="totalPages"></span></span></div>'
)


def to_html(source: pathlib.Path) -> str:
    text = source.read_text(encoding="utf-8")
    # Links between the guides only work in the repository; keep the words.
    text = re.sub(r"\[([^\]]+)\]\((?!https?:)[^)]*\.(?:md|pdf)[^)]*\)", r"\1", text)
    text = text.replace("](images/", f"]({(DOCS / 'images').as_uri()}/")
    body = markdown.markdown(text, extensions=["tables", "fenced_code", "sane_lists"])
    title = re.search(r"<h1>(.*?)</h1>", body).group(1)
    body = body.replace("<h1>", "<h1><small>E-MailCP</small>", 1)
    return f'<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>E-MailCP - {title}</title><style>{STYLE}</style></head><body>{body}</body></html>'


def main() -> None:
    with sync_playwright() as playwright, tempfile.TemporaryDirectory() as folder:
        browser = playwright.chromium.launch()
        page = browser.new_page()
        for name in GUIDES:
            html = pathlib.Path(folder) / f"{name}.html"
            html.write_text(to_html(DOCS / f"{name}.md"), encoding="utf-8")
            page.goto(html.as_uri(), wait_until="load")
            broken = page.evaluate("[...document.images].filter(i => !i.naturalWidth).map(i => i.src)")
            if broken:
                raise SystemExit(f"Missing images: {broken}")
            page.pdf(path=DOCS / f"{name}.pdf", prefer_css_page_size=True, print_background=True, outline=True, tagged=True,
                     display_header_footer=True, header_template="<span></span>", footer_template=FOOTER)
            print(f"docs/{name}.pdf")
        browser.close()


if __name__ == "__main__":
    main()
