import calendar
import hashlib
import ipaddress
import json
import re
import socket
import tempfile
from datetime import datetime, timezone
from html.parser import HTMLParser
from pathlib import Path
from urllib.error import URLError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

import feedparser


ROOT = Path(__file__).resolve().parents[1]
SOURCES_FILE = ROOT / "news_sources.json"
OUTPUT_FILE = ROOT / "data" / "news.json"
MAX_FEED_BYTES = 2_000_000
MAX_ITEMS_PER_SOURCE = 15
MAX_PUBLISHED_ITEMS = 15
MAX_SUMMARY_CHARS = 150


class PlainTextExtractor(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.parts = []
        self.skip_depth = 0

    def handle_starttag(self, tag, attrs):
        if tag.lower() in {"script", "style"}:
            self.skip_depth += 1

    def handle_endtag(self, tag):
        if tag.lower() in {"script", "style"} and self.skip_depth:
            self.skip_depth -= 1

    def handle_data(self, data):
        if not self.skip_depth:
            self.parts.append(data)


def plain_text(value):
    parser = PlainTextExtractor()
    parser.feed(value or "")
    return re.sub(r"\s+", " ", " ".join(parser.parts)).strip()


def validate_https_url(value, label, check_public_host=False):
    parsed = urlsplit(value)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username
        or parsed.password
        or parsed.port not in (None, 443)
    ):
        raise ValueError(f"{label} must be an HTTPS URL on port 443.")

    host = parsed.hostname.lower().rstrip(".")
    if check_public_host:
        try:
            addresses = {ipaddress.ip_address(host)}
        except ValueError:
            addresses = {
                ipaddress.ip_address(result[4][0])
                for result in socket.getaddrinfo(host, 443, type=socket.SOCK_STREAM)
            }
        if not addresses or any(not address.is_global for address in addresses):
            raise ValueError(f"{label} must resolve only to public IP addresses.")
    return host


class SameHostRedirectHandler(HTTPRedirectHandler):
    def redirect_request(self, request, file_pointer, code, message, headers, new_url):
        old_host = validate_https_url(request.full_url, "RSS redirect", check_public_host=True)
        new_host = validate_https_url(new_url, "RSS redirect", check_public_host=True)
        if old_host != new_host:
            raise ValueError("RSS redirects to a different host are not allowed.")
        return super().redirect_request(request, file_pointer, code, message, headers, new_url)


def validate_sources(config):
    sources = config.get("sources")
    if not isinstance(sources, list):
        raise ValueError("'sources' must be a list.")
    if len(sources) > 20:
        raise ValueError("At most 20 RSS sources can be configured.")

    validated = []
    seen_ids = set()
    for source in sources:
        if not isinstance(source, dict):
            raise ValueError("Each source must be an object.")

        source_id = source.get("id")
        name = source.get("name")
        feed_url = source.get("feed_url")
        permission_reference = source.get("permission_reference")
        if not isinstance(source_id, str) or not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,62}", source_id):
            raise ValueError("Each source needs a unique lowercase id.")
        if source_id in seen_ids:
            raise ValueError(f"Duplicate source id: {source_id}")
        if not isinstance(name, str) or not name.strip():
            raise ValueError(f"{source_id}: source name is required.")
        if not isinstance(feed_url, str):
            raise ValueError(f"{source_id}: feed_url is required.")
        validate_https_url(feed_url, f"{source_id}.feed_url", check_public_host=True)
        if source.get("commercial_display_allowed") is not True:
            raise ValueError(f"{source_id}: commercial display permission must be confirmed.")
        if not isinstance(permission_reference, str) or not permission_reference.strip():
            raise ValueError(f"{source_id}: permission_reference is required.")

        allow_summary = source.get("summary_allowed", False)
        if not isinstance(allow_summary, bool):
            raise ValueError(f"{source_id}: summary_allowed must be true or false.")
        summary_limit = source.get("summary_max_chars", MAX_SUMMARY_CHARS)
        if (
            not isinstance(summary_limit, int)
            or isinstance(summary_limit, bool)
            or not 1 <= summary_limit <= MAX_SUMMARY_CHARS
        ):
            raise ValueError(
                f"{source_id}: summary_max_chars must be between 1 and {MAX_SUMMARY_CHARS}."
            )

        validated.append({
            "id": source_id,
            "name": name.strip()[:100],
            "feed_url": feed_url,
            "summary_allowed": allow_summary,
            "summary_max_chars": summary_limit,
        })
        seen_ids.add(source_id)
    return validated


def fetch_feed(source):
    opener = build_opener(SameHostRedirectHandler())
    request = Request(
        source["feed_url"],
        headers={"User-Agent": "Mindle-TRTEXT-NewsFeed/1.0"},
    )
    with opener.open(request, timeout=15) as response:
        final_host = validate_https_url(response.geturl(), "RSS response", check_public_host=True)
        original_host = validate_https_url(source["feed_url"], "RSS feed", check_public_host=True)
        if final_host != original_host:
            raise ValueError("RSS response changed host.")
        body = response.read(MAX_FEED_BYTES + 1)

    if len(body) > MAX_FEED_BYTES:
        raise ValueError(f"{source['id']}: RSS feed exceeds the 2 MB limit.")

    parsed = feedparser.parse(body)
    if parsed.bozo and not parsed.entries:
        raise ValueError(f"{source['id']}: RSS feed could not be parsed.")
    entries = sorted(
        parsed.entries,
        key=lambda entry: published_at(entry) or "",
        reverse=True,
    )[:MAX_ITEMS_PER_SOURCE]
    items = []
    for entry in entries:
        try:
            items.append(make_item(source, entry))
        except ValueError as error:
            print(f"Skipping invalid item from {source['name']}: {error}")
    if entries and not items:
        raise ValueError(f"{source['id']}: no valid headline items were found.")
    return items


def published_at(entry):
    date_tuple = entry.get("published_parsed") or entry.get("updated_parsed")
    if not date_tuple:
        return None
    timestamp = calendar.timegm(date_tuple)
    return datetime.fromtimestamp(timestamp, timezone.utc).isoformat().replace("+00:00", "Z")


def make_item(source, entry):
    title = plain_text(entry.get("title", ""))[:240]
    link = entry.get("link", "")
    if not title:
        raise ValueError(f"{source['id']}: an RSS item has no title.")
    if not isinstance(link, str):
        raise ValueError(f"{source['id']}: an RSS item has no article URL.")
    validate_https_url(link, f"{source['id']} article URL")

    summary = None
    if source["summary_allowed"]:
        summary_limit = min(source["summary_max_chars"], MAX_SUMMARY_CHARS)
        summary = plain_text(entry.get("summary", ""))[:summary_limit] or None

    identity = str(entry.get("id") or link)
    return {
        "id": hashlib.sha256(identity.encode("utf-8")).hexdigest()[:20],
        "title": title,
        "summary": summary,
        "source": source["name"],
        "publishedAt": published_at(entry),
        "sourceUrl": link,
    }


def write_news(items, source_count):
    OUTPUT_FILE.parent.mkdir(parents=True, exist_ok=True)
    previous = None
    try:
        previous = json.loads(OUTPUT_FILE.read_text(encoding="utf-8"))
    except FileNotFoundError:
        pass
    except json.JSONDecodeError:
        pass

    unchanged = (
        isinstance(previous, dict)
        and previous.get("sourcesConfigured") == source_count
        and previous.get("items") == items
    )
    payload = {
        "schemaVersion": 1,
        "contentUpdatedAt": previous.get("contentUpdatedAt") if unchanged else
            datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "sourcesConfigured": source_count,
        "items": items,
    }

    with tempfile.NamedTemporaryFile(
        mode="w",
        encoding="utf-8",
        dir=OUTPUT_FILE.parent,
        delete=False,
        suffix=".tmp",
    ) as temporary:
        json.dump(payload, temporary, ensure_ascii=False, indent=2)
        temporary.write("\n")
        temporary_path = Path(temporary.name)
    temporary_path.replace(OUTPUT_FILE)


def main():
    config = json.loads(SOURCES_FILE.read_text(encoding="utf-8"))
    sources = validate_sources(config)

    items = []
    seen_urls = set()
    for source in sources:
        for item in fetch_feed(source):
            if item["sourceUrl"] in seen_urls:
                continue
            seen_urls.add(item["sourceUrl"])
            items.append(item)

    items.sort(key=lambda item: item["publishedAt"] or "", reverse=True)
    items = items[:MAX_PUBLISHED_ITEMS]
    for page, item in enumerate(items, start=102):
        item["page"] = str(page)

    write_news(items, len(sources))
    print(f"Published {len(items)} headlines from {len(sources)} permitted sources.")


if __name__ == "__main__":
    main()
