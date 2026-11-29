#!/usr/bin/env python3
"""Scrape the per-model Ollama Cloud pricing table from https://ollama.com/cloud.

Produces the canonical JSON pricing table consumed (and embedded) by the router
(task #176):

    {
      "schemaVersion": 1,
      "source": "https://ollama.com/cloud",
      "scrapedAt": "2026-11-29T00:00:00Z",
      "currency": "USD",
      "models": {
        "gpt-oss:20b": { "inputPricePerMillion": 0.07, "cachedInputPricePerMillion": 0.035, "outputPricePerMillion": 0.3 },
        "deepseek-v4.1-flash": {
          "inputPricePerMillion": 0.3, "cachedInputPricePerMillion": 0.006, "outputPricePerMillion": 1.2,
          "offPeak": { "inputPricePerMillion": 0.15, "cachedInputPricePerMillion": 0.003, "outputPricePerMillion": 0.6 }
        }
      }
    }

All prices are USD per 1,000,000 tokens (ollama.com's "Prices are per million
tokens"). A `-` cell on the site means the rate is not offered and is written
as `null`. Model keys are the canonical library names from the
`/library/<name>` links, verbatim (tags preserved, e.g. `gpt-oss:20b`), sorted
alphabetically. `offPeak` is present ONLY for models with an off-peak row on
the site (the resolver deliberately uses peak rates).

Stdlib-only (Python 3): urllib.request, html.parser, json, datetime, argparse,
os, re, sys, tempfile. No third-party packages, no network in --self-test.

Usage:
    python3 scripts/scrape_ollama_cloud_pricing.py            # scrape + write default file
    python3 scripts/scrape_ollama_cloud_pricing.py --check    # verify embedded file is current (exit 1 on diff, no write)
    python3 scripts/scrape_ollama_cloud_pricing.py --self-test  # offline parser guard (exit 0 on success)
    python3 scripts/scrape_ollama_cloud_pricing.py --url FILE_OR_URL --out /tmp/pricing.json

Exit codes: 0 = ok (or self-test passed), 1 = --check found a diff, 2 = network
failure, 3 = parse failure (no models found), 4 = write failure. On any failure
the existing --out file is left untouched (writes are atomic via temp+replace
and only happen after a fully successful parse).
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import tempfile
from collections import OrderedDict
from datetime import datetime, timezone
from html.parser import HTMLParser
from pathlib import Path
from urllib.error import URLError
from urllib.parse import urljoin
from urllib.request import Request, urlopen

DEFAULT_URL = "https://ollama.com/cloud"
CURRENCY = "USD"
SCHEMA_VERSION = 1
USER_AGENT = "ollama-router-pricing-scraper/1.0 (task #176)"
OFF_PEAK_MARKER = "(Off-Peak)"

# Cell texts meaning "not offered" on the site.
_NULL_CELLS = {"", "-", "—", "–"}

# The built-in fixture used by --self-test: a miniature of the live page's
# "Model pricing" table (peak row, nulls, tagged model, off-peak rows for one
# model, an unrelated non-pricing table, and an off-peak row listed FIRST for
# a second model to prove first-order-independence).
SELF_TEST_HTML = """
<!doctype html><html><head><title>Ollama Cloud</title></head><body>
  <table class="nav"><tr><td>Home</td><td>Pricing</td></tr></table>
  <h2>Model pricing</h2>
  <p>Prices are per million tokens. Off-peak pricing apply outside 12:00 and 18:00 UTC on weekdays.</p>
  <table class="pricing">
    <thead><tr><th>Model</th><th>Input</th><th>Cached input</th><th>Output</th></tr></thead>
    <tbody>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/gpt-oss:20b">gpt-oss:20b</a></td>
        <td class="border-t px-4 py-3 text-right">$0.07</td>
        <td class="border-t px-4 py-3 text-right">$0.035</td>
        <td class="border-t px-4 py-3 text-right">$0.3</td>
      </tr>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/clef">clef</a></td>
        <td class="border-t px-4 py-3 text-right">$0.24</td>
        <td class="border-t px-4 py-3 text-right">-</td>
        <td class="border-t px-4 py-3 text-right">-</td>
      </tr>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/deepseek-v4.1-flash">deepseek-v4.1-flash</a></td>
        <td class="border-t px-4 py-3 text-right">$0.3</td>
        <td class="border-t px-4 py-3 text-right">$0.006</td>
        <td class="border-t px-4 py-3 text-right">$1.2</td>
      </tr>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/deepseek-v4.1-flash">deepseek-v4.1-flash (Off-Peak)</a></td>
        <td class="border-t px-4 py-3 text-right">$0.15</td>
        <td class="border-t px-4 py-3 text-right">$0.003</td>
        <td class="border-t px-4 py-3 text-right">$0.6</td>
      </tr>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/beam">beam</a> (Off-Peak)</td>
        <td class="border-t px-4 py-3 text-right">$0.05</td>
        <td class="border-t px-4 py-3 text-right">$0.01</td>
        <td class="border-t px-4 py-3 text-right">$0.2</td>
      </tr>
      <tr>
        <td class="border-t border-neutral-200 px-4 py-3"><a href="/library/beam">beam</a></td>
        <td class="border-t px-4 py-3 text-right">$0.125</td>
        <td class="border-t px-4 py-3 text-right">$0.015</td>
        <td class="border-t px-4 py-3 text-right">$0.4</td>
      </tr>
    </tbody>
  </table>
</body></html>
"""


class _Cell:
    __slots__ = ("text", "anchors")

    def __init__(self) -> None:
        self.text = ""
        self.anchors = []  # list of (href, anchor_text)

    def add(self, data: str) -> None:
        self.text += data


class TableExtractor(HTMLParser):
    """Collects every <table> as a list of rows; each row is a list of cells.

    A cell carries its concatenated text plus the (href, text) of every anchor
    it contains. Nested tables are tracked on a stack so an inner table does
    not corrupt the outer one.
    """

    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self.tables = []
        self._table_stack = []  # list of tables currently open
        self._row_stack = []    # list of rows (one per open <tr> in the top table)
        self._cell_stack = []   # list of cells currently open
        self._anchor_stack = []  # list of [href, anchor_text] currently open

    @property
    def _top_table(self):
        return self._table_stack[-1] if self._table_stack else None

    @property
    def _top_row(self):
        return self._row_stack[-1] if self._row_stack else None

    @property
    def _top_cell(self):
        return self._cell_stack[-1] if self._cell_stack else None

    @property
    def _top_anchor(self):
        return self._anchor_stack[-1] if self._anchor_stack else None

    def handle_starttag(self, tag, attrs):
        if tag == "table":
            self._table_stack.append([])
        elif tag == "tr" and self._top_table is not None:
            self._top_table.append([])
            self._row_stack.append(self._top_table[-1])
        elif tag in ("td", "th") and self._top_row is not None:
            cell = _Cell()
            self._top_row.append(cell)
            self._cell_stack.append(cell)
        elif tag == "a" and self._top_cell is not None:
            href = ""
            for key, value in attrs:
                if key == "href" and value:
                    href = value
                    break
            self._anchor_stack.append([href, ""])

    def handle_endtag(self, tag):
        if tag == "table" and self._table_stack:
            self.tables.append(self._table_stack.pop())
            # Discard any dangling rows/cells for the table we just closed.
            if self._row_stack:
                self._row_stack.pop()
            if self._cell_stack:
                self._cell_stack.clear()
        elif tag == "tr" and self._row_stack:
            self._row_stack.pop()
        elif tag in ("td", "th") and self._cell_stack:
            self._cell_stack.pop()
        elif tag == "a" and self._anchor_stack:
            href, text = self._anchor_stack.pop()
            if self._top_cell is not None:
                self._top_cell.anchors.append((href, text))

    def handle_data(self, data):
        if self._top_anchor is not None:
            self._top_anchor[1] += data
        if self._top_cell is not None:
            self._top_cell.add(data)


def parse_price(text: str | None) -> float | None:
    """Parse one price cell: `$0.125` -> 0.125; a dash / empty cell -> None."""
    if text is None:
        return None
    s = text.strip().replace(",", "")
    if s in _NULL_CELLS:
        return None
    if s.startswith("$"):
        s = s[1:].strip()
    if s in _NULL_CELLS:
        return None
    try:
        return float(s)
    except ValueError:
        return None


def _model_name(cell: _Cell) -> str | None:
    """The canonical model key of a model cell: the first /library/ anchor's
    text with any trailing "(Off-Peak)" marker stripped (verbatim otherwise, tags
    preserved). A cell WITHOUT a /library/ anchor is not a model row (e.g. the
    table header) -> None. Requiring the anchor is the robust discriminator that
    keeps header/nav cells out of the table. The marker is stripped from the
    anchor text (live page) so an off-peak row still yields its parent's clean
    name; the marker may also sit OUTSIDE the anchor (cell text only), which the
    strip simply leaves untouched."""
    for href, text in cell.anchors:
        if href.lstrip("/").startswith("library/"):
            cleaned = re.sub(r"\s+", " ", text).strip()
            cleaned = re.sub(r"\s*\(Off-Peak\)\s*$", "", cleaned, flags=re.IGNORECASE).strip()
            if cleaned:
                return cleaned
    return None


def _is_off_peak(cell: _Cell) -> bool:
    return cell.text.strip().lower().endswith(OFF_PEAK_MARKER.lower())


def extract_model_pricing(rows) -> "OrderedDict[str, dict]":
    """Reduce the pricing table's rows to an ordered {model: entry} dict.

    Order-independent: both the peak and the off-peak rows carry the model
    name in their own anchor (the off-peak row's anchor text is the bare name;
    the "(Off-Peak)" marker sits in the cell text OUTSIDE the anchor), so a
    row is attributed by its own anchor regardless of whether the peak or the
    off-peak row is listed first. Keys are sorted case-insensitively and each
    entry uses the fixed input/cachedInput/output/offPeak field order.
    """
    peak = {}   # name -> (input, cached, output)
    offpeak = {}  # name -> (input, cached, output)

    for row in rows:
        if len(row) < 4:
            continue
        model_cell = row[0]
        name = _model_name(model_cell)
        if not name:
            continue
        prices = (parse_price(row[1].text), parse_price(row[2].text), parse_price(row[3].text))
        if _is_off_peak(model_cell):
            offpeak[name] = prices
        else:
            peak[name] = prices

    models: "OrderedDict[str, dict]" = OrderedDict()
    for name in sorted(set(peak) | set(offpeak), key=lambda k: k.lower()):
        entry = OrderedDict()
        if name in peak:
            entry["inputPricePerMillion"] = peak[name][0]
            entry["cachedInputPricePerMillion"] = peak[name][1]
            entry["outputPricePerMillion"] = peak[name][2]
        else:
            # An off-peak row with no peak row: peak rates are null (unpriced).
            entry["inputPricePerMillion"] = None
            entry["cachedInputPricePerMillion"] = None
            entry["outputPricePerMillion"] = None
        if name in offpeak:
            entry["offPeak"] = _rate_object(*offpeak[name])
        models[name] = entry

    return models


def _rate_object(input_price, cached_input_price, output_price) -> "OrderedDict[str, float | None]":
    return OrderedDict(
        [
            ("inputPricePerMillion", input_price),
            ("cachedInputPricePerMillion", cached_input_price),
            ("outputPricePerMillion", output_price),
        ]
    )


def _find_pricing_table(tables):
    """Pick the model-pricing table: the first table with >=1 row whose first
    cell links to a /library/ anchor. Returns the list of its data rows (rows
    with >= 4 cells), or None."""
    for table in tables:
        for row in table:
            if row and len(row) >= 4 and _model_name(row[0]) is not None:
                # Confirm this is the pricing table by scanning the whole table
                # for the model-pricing shape (a header row with no /library/
                # link is fine; we return ALL >=4-cell rows including headers,
                # which are filtered downstream by _model_name).
                return [r for r in table if len(r) >= 4]
    return None


def build_document(url: str, rows) -> OrderedDict:
    models = extract_model_pricing(rows)
    if not models:
        raise ValueError("no model pricing rows found")

    return OrderedDict(
        [
            ("schemaVersion", SCHEMA_VERSION),
            ("source", url),
            ("scrapedAt", datetime.now(timezone.utc).strftime("%Y-%m-%dT00:00:00Z")),
            ("currency", CURRENCY),
            ("models", models),
        ]
    )


def serialize(doc: OrderedDict) -> str:
    # Deterministic byte output: 2-space indent, fixed key order (models are
    # pre-sorted; each entry has the fixed input/cachedInput/output/offPeak
    # order), trailing newline.
    return json.dumps(doc, indent=2, ensure_ascii=False) + "\n"


def _fetch_html(url: str) -> str:
    is_file = url.startswith("file://")
    if is_file:
        path = url[len("file://") :]
        with open(path, "r", encoding="utf-8") as fh:
            return fh.read()
    request = Request(url, headers={"User-Agent": USER_AGENT})
    with urlopen(request, timeout=30) as response:  # noqa: S310 (https by default)
        body = response.read()
    return body.decode("utf-8", errors="replace")


def parse_html(html: str) -> list:
    extractor = TableExtractor()
    extractor.feed(html)
    extractor.close()
    return extractor.tables


def default_out_path() -> Path:
    repo_root = Path(__file__).resolve().parent.parent
    return repo_root / "src" / "OllamaRouter" / "Resources" / "ollama-cloud-pricing.json"


def _atomic_write(path: Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=str(path.parent), prefix=".ollama-cloud-pricing.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(content)
        os.replace(tmp, str(path))
    except BaseException:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise


def run_self_test() -> int:
    tables = parse_html(SELF_TEST_HTML)
    rows = _find_pricing_table(tables)
    if rows is None:
        print("self-test FAIL: no pricing table found", file=sys.stderr)
        return 3

    doc = build_document("self-test", rows)

    # Schema assertions.
    assert doc["schemaVersion"] == SCHEMA_VERSION, doc
    assert doc["currency"] == CURRENCY, doc
    assert isinstance(doc["scrapedAt"], str) and re.match(r"^\d{4}-\d{2}-\d{2}T00:00:00Z$", doc["scrapedAt"]), doc
    models = doc["models"]
    assert set(models) == {"beam", "clef", "deepseek-v4.1-flash", "gpt-oss:20b"}, models.keys()

    # Sorted keys.
    assert list(models) == sorted(models, key=lambda k: k.lower()), list(models)

    # Fixed per-entry field order.
    assert list(models["gpt-oss:20b"]) == [
        "inputPricePerMillion",
        "cachedInputPricePerMillion",
        "outputPricePerMillion",
    ], list(models["gpt-oss:20b"])
    assert list(models["deepseek-v4.1-flash"]) == [
        "inputPricePerMillion",
        "cachedInputPricePerMillion",
        "outputPricePerMillion",
        "offPeak",
    ], list(models["deepseek-v4.1-flash"])

    # Value assertions.
    assert models["gpt-oss:20b"]["inputPricePerMillion"] == 0.07
    assert models["gpt-oss:20b"]["cachedInputPricePerMillion"] == 0.035
    assert models["gpt-oss:20b"]["outputPricePerMillion"] == 0.3

    # Nulls for a not-offered cell.
    assert models["clef"]["cachedInputPricePerMillion"] is None
    assert models["clef"]["outputPricePerMillion"] is None
    assert models["clef"]["inputPricePerMillion"] == 0.24

    # Peak + off-peak (peak-row-first).
    assert models["deepseek-v4.1-flash"]["inputPricePerMillion"] == 0.3
    assert models["deepseek-v4.1-flash"]["offPeak"]["inputPricePerMillion"] == 0.15
    assert models["deepseek-v4.1-flash"]["offPeak"]["cachedInputPricePerMillion"] == 0.003
    assert models["deepseek-v4.1-flash"]["offPeak"]["outputPricePerMillion"] == 0.6

    # Off-peak-row-first (beam) still attaches to the peak entry.
    assert models["beam"]["inputPricePerMillion"] == 0.125
    assert models["beam"]["offPeak"]["inputPricePerMillion"] == 0.05
    assert models["beam"]["offPeak"]["outputPricePerMillion"] == 0.2

    # The serialized form round-trips and is valid JSON.
    text = serialize(doc)
    reloaded = json.loads(text)
    assert reloaded == json.loads(json.dumps(doc)), "round-trip mismatch"

    print("self-test PASS: parsed %d models, schema + ordering + off-peak assertions hold" % len(models))
    return 0


def cmd_scrape(args) -> int:
    url = args.url
    try:
        html = _fetch_html(url)
    except (URLError, OSError, ValueError) as exc:
        print("ERROR: failed to fetch %s: %s" % (url, exc), file=sys.stderr)
        return 2

    tables = parse_html(html)
    rows = _find_pricing_table(tables)
    if rows is None:
        print("ERROR: no model pricing table found in %s (did the page layout change?)" % url, file=sys.stderr)
        return 3

    try:
        doc = build_document(url, rows)
    except ValueError as exc:
        print("ERROR: %s" % exc, file=sys.stderr)
        return 3

    content = serialize(doc)
    model_count = len(doc["models"])
    off_peak_count = sum(1 for m in doc["models"].values() if "offPeak" in m)

    if args.check:
        target = Path(args.out)
        existing = None
        if target.exists():
            try:
                existing = target.read_text(encoding="utf-8")
            except OSError as exc:
                print("ERROR: could not read %s: %s" % (target, exc), file=sys.stderr)
                return 4
        print("summary: %d models (%d with offPeak), source=%s" % (model_count, off_peak_count, url))
        if existing is None:
            print("check: %s does not exist (would be created) -> DIFF" % target)
            return 1
        # Compare ignoring only the scrapedAt stamp (time-of-scrape is not part
        # of the data); everything else must be byte-identical.
        def without_stamp(s: str) -> str:
            return re.sub(r'("scrapedAt":\s*")[^"]*(")', r"\g<1>STAMP\g<2>", s)

        if without_stamp(existing) == without_stamp(content):
            print("check: %s is up to date" % target)
            return 0
        print("check: %s differs from a fresh scrape (see above summary) -> DIFF" % target)
        return 1

    try:
        _atomic_write(Path(args.out), content)
    except OSError as exc:
        print("ERROR: failed to write %s: %s (existing file left untouched)" % (args.out, exc), file=sys.stderr)
        return 4

    print("wrote %s (%d models, %d with offPeak)" % (args.out, model_count, off_peak_count))
    return 0


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--url", default=DEFAULT_URL, help="URL or file:// path of the ollama.com/cloud page")
    parser.add_argument("--out", default=None, help="output path (default: the embedded resource path in the repo)")
    parser.add_argument("--check", action="store_true", help="compare against --out; exit 1 on diff; never writes")
    parser.add_argument("--self-test", action="store_true", help="run the offline parser fixture and exit")
    args = parser.parse_args(argv)

    if args.self_test:
        return run_self_test()

    if args.out is None:
        args.out = str(default_out_path())

    return cmd_scrape(args)


if __name__ == "__main__":
    sys.exit(main())
