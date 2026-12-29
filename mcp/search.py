"""Only search terms go to the search providers. No local files or browser profile."""
import json
import os
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
from urllib.parse import urlencode
from urllib.request import getproxies, urlopen
sys.path.insert(0, str(Path(__file__).resolve().parent / "packages"))
from ddgs import DDGS

request = json.loads(sys.stdin.buffer.read())
proxy = os.environ.get("HTTPS_PROXY") or os.environ.get("HTTP_PROXY") or getproxies().get("http")
limit = request["limit"]
items = []
for backend in ("duckduckgo,yahoo,mojeek", "bing_rss", "brave"):
    try:
        if backend == "bing_rss":
            url = "https://www.bing.com/search?" + urlencode({"format":"rss","q":request["query"]})
            with urlopen(url, timeout=5) as response:
                doc = ET.fromstring(response.read(1048576))
            results = [{"title":x.findtext("title"), "href":x.findtext("link"),
                        "body":x.findtext("description")} for x in doc.findall("./channel/item")]
        else:
            results = DDGS(timeout=4, proxy=proxy).text(request["query"], max_results=max(limit, 5), backend=backend)
    except Exception:
        continue
    for r in results:
        url = r.get("href") or ""
        if backend == "brave" and url.startswith("/go/v1/"):
            url = "https://search.brave.com" + url
        if url.startswith(("http://", "https://")) and len(url) <= 2000:
            items.append({"title": (r.get("title") or "")[:180], "url": url, "summary": (r.get("body") or "")[:600]})
    if items:
        break
print(json.dumps(items[:limit]))
