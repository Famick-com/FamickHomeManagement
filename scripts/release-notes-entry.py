#!/usr/bin/env python3
"""Turn a CHANGELOG.md section into a famick.com/release-notes entry.

Usage: release-notes-entry.py <section.md> <version> <yyyy-mm-dd>

<section.md> is the body of a "## <version>" section, without its heading (what docker-image.yml's
release-notes job extracts). The entry is printed as JSON:

    {"date": ..., "title": ..., "summary": ..., "highlights": [...]}

- summary: the section's first paragraph (its intro).
- title and highlights: from an optional block in the section, which GitHub and the changelog
  render as nothing:

      <!-- release-notes
      title: Shared chores and a meal planner that shops for you
      - Share a chore between members, or have them take turns
      - Add what the week's meals need to your shopping list
      -->

  Without it, the title is "Self-hosted <version>" and the highlights are the section's ###
  headings, leaving out the ones that aren't features.

Exits 1 when the section has no intro or a field is over its limit, before anything is published.

The page shows plain text, so Markdown emphasis and code marks are stripped.
"""

import json
import re
import sys

NOT_FEATURES = ("before you upgrade", "under the hood", "api and under the hood")
MAX_TITLE = 70
MAX_SUMMARY = 600
MAX_HIGHLIGHT = 90
MAX_HIGHLIGHTS = 6


def plain(text: str) -> str:
    """Drop Markdown marks but keep what they wrap, including underscores inside words."""
    # Code spans keep their contents verbatim: set them aside before touching links or emphasis.
    spans: list[str] = []
    text = re.sub(r"`([^`]*)`", lambda m: spans.append(m.group(1)) or f"\0{len(spans) - 1}\0", text)
    text = re.sub(r"\[([^\]]+)\]\([^)]+\)", r"\1", text)  # [text](link) -> text
    # Bold and emphasis in one pass over the original text, so adjacent spans (**a**_b_) are
    # each seen with their own boundaries; underscores inside words (snake_case) are not marks.
    # Repeated until nothing changes, so nested spans (**a _b_**) lose their inner marks too.
    # Underscore marks count only at word boundaries, so meal__plan__id and snake_case stay whole;
    # asterisks also work inside words (file_*name*), as in CommonMark.
    emphasis = re.compile(r"\*\*(.+?)\*\*|(?<!\w)__(.+?)__(?!\w)|\*(\S(?:.*?\S)?)\*|(?<!\w)_(\S(?:.*?\S)?)_(?!\w)")
    while (stripped := emphasis.sub(lambda m: next(g for g in m.groups() if g is not None), text)) != text:
        text = stripped
    text = re.sub(r"\0(\d+)\0", lambda m: spans[int(m.group(1))], text)
    return " ".join(text.split())


def entry(section: str, version: str, date: str) -> dict:
    title = None
    highlights = []
    block = re.search(r"<!--\s*release-notes\s*\n(.*?)-->", section, re.S)
    if block:
        for line in block.group(1).splitlines():
            line = line.strip()
            if line.lower().startswith("title:"):
                title = plain(line[len("title:"):])
            elif line.startswith("- "):
                highlights.append(plain(line[2:]))
    body = re.sub(r"<!--.*?-->", "", section, flags=re.S)
    # docker-image.yml appends the image name as the last line; it is not part of the notes.
    body = re.sub(r"\n\*\*Docker image:\*\*[^\n]*\s*$", "", body)

    # The intro is the prose before the section's first heading, and only that: a section that
    # opens with a heading has no intro, rather than borrowing a feature's description.
    opening = re.split(r"^#", body, maxsplit=1, flags=re.M)[0]
    paragraphs = [p.strip() for p in re.split(r"\n\s*\n", opening) if p.strip()]
    intro = next((p for p in paragraphs if not p.startswith(("- ", "|", ">"))), "")

    if not highlights:
        highlights = [
            plain(heading)
            for heading in re.findall(r"^###\s+(.+)$", body, re.M)
            if plain(heading).lower() not in NOT_FEATURES
        ]

    result = {
        "date": date,
        "title": title or f"Self-hosted {version}",
        "summary": plain(intro),
        "highlights": highlights[:MAX_HIGHLIGHTS],
    }

    problems = []
    if not result["summary"]:
        problems.append("the section has no intro paragraph for the summary")
    elif len(result["summary"]) > MAX_SUMMARY:
        problems.append(f"the intro is {len(result['summary'])} characters (max {MAX_SUMMARY})")
    if len(result["title"]) > MAX_TITLE:
        problems.append(f"the title is {len(result['title'])} characters (max {MAX_TITLE})")
    if any(not h for h in result["highlights"]):
        problems.append("a highlight is empty")
    problems += [f"a highlight is {len(h)} characters (max {MAX_HIGHLIGHT}): {h}"
                 for h in result["highlights"] if len(h) > MAX_HIGHLIGHT]
    if problems:
        raise ValueError("; ".join(problems))
    return result


def main() -> int:
    if len(sys.argv) != 4:
        print(__doc__.strip().splitlines()[2], file=sys.stderr)
        return 2
    path, version, date = sys.argv[1:]
    if not re.fullmatch(r"\d{4}-\d{2}-\d{2}", date):
        print(f"not a date: {date}", file=sys.stderr)
        return 2
    try:
        with open(path, encoding="utf-8") as f:
            print(json.dumps(entry(f.read(), version, date), indent=2, ensure_ascii=False))
    except ValueError as e:
        print(f"{path}: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
