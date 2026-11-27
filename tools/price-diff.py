#!/usr/bin/env python3
"""Compare saved provider pages with the monthly prices in PlanPriceList.cs."""

import argparse
from decimal import Decimal
from pathlib import Path
import re


ENTRY_KEY = r'\[\s*\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*\)\s*\]'
ENTRY = re.compile(
    ENTRY_KEY + r'\s*=\s*new\s*(?:PlanPrice\s*)?\(\s*"([^"]+)"\s*,\s*'
    r'(\d[\d_]*(?:\.[\d_]+)?)\s*[dD]?\s*,\s*"([A-Z]{3})"\s*,\s*'
    r'(?:true|false)\s*,\s*(\w+)\s*,'
)
# Keep quoted strings intact, including the // in a source URL.
CS_COMMENTS = re.compile(r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*[\s\S]*?\*/')
PAGES = {
    "ClaudeSource": "claude",
    "ChatGptPlusSource": "chatgpt-plus",
    "ChatGptBusinessSource": "chatgpt-business",
    "GeminiSource": "gemini",
}
AMOUNT = r'\d+(?:[.,]\d+)?'
MONEY = re.compile(
    rf'(?P<prefix>US\$|\$|€|\bUSD\b|\bEUR\b)\s*(?P<after>{AMOUNT})'
    rf'|(?P<before>{AMOUNT})\s*(?P<suffix>US\$|\$|€|USD\b|EUR\b)', re.I
)
CURRENCY = {"$": "USD", "US$": "USD", "€": "EUR"}
DISCOUNT = re.compile(r'annual|yearly|per year|/year|jährlich|jährliche|first \d|erste[nr]?\s+\d', re.I)
MONTHLY = re.compile(r'billed monthly|monthly billing|monthly plan|monatliche[rn]?\s+zahlung', re.I)


def advertised_amount(sections, currency):
    """Prefer explicitly monthly billing and leave competing prices unresolved."""
    candidates = set()
    monthly = set()
    for section in sections:
        matches = list(MONEY.finditer(section))
        for index, match in enumerate(matches):
            unit = (match["prefix"] or match["suffix"]).upper()
            if CURRENCY.get(unit, unit) != currency:
                continue
            end = matches[index + 1].start() if index + 1 < len(matches) else len(section)
            terms = re.split(r'[.;!?](?:\s|$)|\bor\b|\boder\b', section[match.end():end], maxsplit=1, flags=re.I)[0]
            if DISCOUNT.search(terms):
                continue
            value = Decimal((match["after"] or match["before"]).replace(",", "."))
            candidates.add(value)
            if MONTHLY.search(terms):
                monthly.add(value)
    values = monthly or candidates
    return next(iter(values)) if len(values) == 1 else None


def plan_sections(page, names):
    # Include unlisted tiers so their prices cannot spill into the previous card.
    tiers = names | {"Free", "Team", "Business", "Enterprise", "Ultra"}
    alternatives = "|".join(re.escape(name) for name in sorted(tiers, key=len, reverse=True))
    heading = re.compile(
        rf'^\s*(?:(?:Claude|Google(?:\s+AI)?|Gemini|ChatGPT)\s+)?({alternatives})'
        r'(?=\s*$|\s*[:|$€-]|\s+(?:USD|EUR|\d))', re.I
    )
    sections = {}
    card = None
    for line in page.splitlines():
        line = line.strip()
        if match := heading.match(line):
            card = []
            sections.setdefault(match[1].casefold(), []).append(card)
        if card is not None and line:
            card.append(line)
    return {name: [" ".join(card) for card in cards] for name, cards in sections.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prices", nargs="?", type=Path, default=Path(".tmp/prices"))
    parser.add_argument("list_path", nargs="?", type=Path, default=Path("src/AiUsage/Stats/PlanPriceList.cs"))
    args = parser.parse_args()
    source = CS_COMMENTS.sub(lambda m: m[0] if m[0].startswith('"') else " ",
                             args.list_path.read_text(encoding="utf-8-sig"))
    entries = ENTRY.findall(source)
    if not entries or len(entries) != len(re.findall(ENTRY_KEY, source)):
        parser.error("Could not read all plan price entries")

    pages = {file.stem: file.read_text(encoding="utf-8-sig") for file in args.prices.glob("*.txt")}
    for provider, key, name, stored, currency, source_key in entries:
        page = pages.get(PAGES.get(source_key), "")
        if source_key in {"ChatGptPlusSource", "ChatGptBusinessSource"}:
            # The Team alias shares the Business article and its per-seat price.
            sections = [page]
        else:
            names = {entry[2] for entry in entries if entry[5] == source_key}
            sections = plan_sections(page, names).get(name.casefold(), [])
        new = advertised_amount(sections, currency)
        old = Decimal(stored.replace("_", ""))
        result = "not found" if new is None else "same" if new == old else f"changed {old} -> {new}"
        print(f"{provider} {key}: {result}")


if __name__ == "__main__":
    main()
