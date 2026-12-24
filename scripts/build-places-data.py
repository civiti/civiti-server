#!/usr/bin/env python3
"""Builds the address, landmark and sector data behind /api/places (see docs/technical/places-search.md).

    python3 scripts/build-places-data.py --cache /tmp/places-cache

Downloads into the cache folder whatever is not there yet, then writes
Civiti.Infrastructure/Services/Places/Data/bucharest-places.bin.gz. Use an empty cache folder to
get fresh data. Only the Python 3 standard library is needed. The same cache always gives the same
bytes, so a rebuild without new data leaves no diff.

Sources
  - OpenStreetMap through the Overpass API: streets, house numbers, landmarks (ODbL)
  - ANCPI, the national cadastre: the six sector polygons (CC BY 4.0)
"""
import argparse
import csv
import gzip
import io
import json
import math
import os
import re
import sys
import time
import unicodedata
import urllib.parse
import urllib.request
from collections import Counter, defaultdict

OVERPASS = "https://overpass-api.de/api/interpreter"
ANCPI = ("https://services-eu1.arcgis.com/tt6hwS9xmcvnRjQC/arcgis/rest/services/"
         "AUAdministrativeUnitRomania/FeatureServer/1/query")
SECTOR_CODES = {"179141": 1, "179150": 2, "179169": 3, "179178": 4, "179187": 5, "179196": 6}
USER_AGENT = "places-data-build/1.0"
BBOX = "44.32,25.95,44.56,26.24"  # a little wider than the six sectors; cut to them later
FORMAT_VERSION = 1

QUERIES = {
    "osm-streets.json": f"[out:json][timeout:240][bbox:{BBOX}];way[highway][name];out body geom;",
    "osm-addresses.tsv": (
        f'[out:csv(::type,::id,::lat,::lon,"addr:street","addr:place","addr:housenumber";true;"\\t")]'
        f'[timeout:240][bbox:{BBOX}];nwr["addr:housenumber"];out center;'),
    "osm-landmarks.json": f"""[out:json][timeout:240][bbox:{BBOX}];(
nwr[leisure~"^(park|garden|nature_reserve|stadium|sports_centre)$"][name];
nwr[place~"^(square|neighbourhood|suburb|quarter)$"][name];
nwr[railway~"^(station|halt|tram_stop)$"][name];
nwr[public_transport~"^(platform|stop_position)$"][name];
nwr[highway=bus_stop][name];
nwr[amenity~"^(school|kindergarten|hospital|university|college|marketplace|townhall|police|fire_station|theatre|library|courthouse|place_of_worship|bus_station)$"][name];
nwr[shop=mall][name];
nwr[tourism~"^(museum|zoo)$"][name];
nwr[landuse~"^(cemetery|residential)$"][name];
nwr[natural=water][name];
);out tags center;""",
    "osm-areas.json": f"""[out:json][timeout:240][bbox:{BBOX}];(
way[leisure~"^(park|nature_reserve)$"][name];relation[leisure~"^(park|nature_reserve)$"][name];
way[landuse=cemetery][name];relation[landuse=cemetery][name];
way[natural=water][name];relation[natural=water][name];
);out body geom;""",
}

# --- download ---------------------------------------------------------------------------------


def request(url, data=None):
    req = urllib.request.Request(url, data=data, headers={"User-Agent": USER_AGENT, "Accept-Encoding": "gzip"})
    with urllib.request.urlopen(req, timeout=300) as response:
        body = response.read()
        return gzip.decompress(body) if response.headers.get("Content-Encoding") == "gzip" else body


def download(cache):
    os.makedirs(cache, exist_ok=True)
    jobs = {name: (OVERPASS, urllib.parse.urlencode({"data": q}).encode()) for name, q in QUERIES.items()}
    codes = ",".join(f"'{c}'" for c in SECTOR_CODES)
    jobs["ancpi-sectors.geojson"] = (ANCPI + "?" + urllib.parse.urlencode({
        "where": f"nationalCode IN ({codes})", "outFields": "name_1,nationalCode,inspireId_versionId",
        "returnGeometry": "true", "outSR": "4326", "f": "geojson"}), None)

    for name, (url, data) in jobs.items():
        path = os.path.join(cache, name)
        if os.path.exists(path):
            continue
        wait = 20
        for attempt in range(1, 8):
            try:
                print(f"downloading {name} (attempt {attempt})", flush=True)
                body = request(url, data)
                break
            except OSError as error:
                # Overpass answers 429/502/504 when it is busy and asks for exponential backoff.
                print(f"  {error}; waiting {wait} s", flush=True)
                time.sleep(wait)
                wait *= 2
        else:
            sys.exit(f"could not download {name}")
        with open(path + ".part", "wb") as file:
            file.write(body)
        os.replace(path + ".part", path)
        time.sleep(5)


# --- geometry, in metres on a local flat projection ---------------------------------------------

LAT0 = 44.43
KX = math.cos(math.radians(LAT0)) * 111320.0
KY = 110574.0 + 1117.0 * math.sin(math.radians(LAT0)) ** 2


def to_xy(lon, lat):
    return lon * KX, lat * KY


def segment_distance(px, py, ax, ay, bx, by):
    dx, dy = bx - ax, by - ay
    length = dx * dx + dy * dy
    t = 0.0 if length == 0 else max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / length))
    return math.hypot(px - ax - t * dx, py - ay - t * dy)


def simplify(points, tolerance):
    """Douglas-Peucker on xy points."""
    keep = [False] * len(points)
    keep[0] = keep[-1] = True
    stack = [(0, len(points) - 1)]
    while stack:
        a, b = stack.pop()
        worst, index = tolerance, None
        for i in range(a + 1, b):
            d = segment_distance(*points[i], *points[a], *points[b])
            if d > worst:
                worst, index = d, i
        if index is not None:
            keep[index] = True
            stack += [(a, index), (index, b)]
    return [p for p, k in zip(points, keep) if k]


class Sectors:
    """Point in polygon, with the edges of each polygon bucketed by latitude."""

    ROW = 50.0

    def __init__(self, geojson):
        self.rings = {}
        self.versions = set()
        for feature in geojson["features"]:
            number = SECTOR_CODES[feature["properties"]["nationalCode"]]
            geometry = feature["geometry"]
            polygons = geometry["coordinates"] if geometry["type"] == "MultiPolygon" else [geometry["coordinates"]]
            self.rings[number] = [[(p[0], p[1]) for p in ring] for polygon in polygons for ring in polygon]
            self.versions.add(feature["properties"]["inspireId_versionId"][:8])
        if len(self.rings) != 6:
            sys.exit(f"expected six sectors, got {sorted(self.rings)}")
        self.rows = {}
        for number, rings in self.rings.items():
            rows = defaultdict(list)
            for ring in rings:
                xy = [to_xy(*p) for p in ring]
                for (ax, ay), (bx, by) in zip(xy, xy[1:]):
                    for row in range(int(min(ay, by) // self.ROW), int(max(ay, by) // self.ROW) + 1):
                        rows[row].append((ax, ay, bx, by))
            self.rows[number] = rows

    def at(self, x, y):
        row = int(y // self.ROW)
        for number in sorted(self.rows):
            inside = False
            for ax, ay, bx, by in self.rows[number].get(row, ()):
                if (ay > y) != (by > y) and x < (bx - ax) * (y - ay) / (by - ay) + ax:
                    inside = not inside
            if inside:
                return number
        return 0


# --- names --------------------------------------------------------------------------------------

STREET_TYPES = ("Strada|Bulevardul|Calea|Șoseaua|Aleea|Intrarea|Piața|Piațeta|Drumul|Splaiul|Fundătura|Pasajul|"
                "Prelungirea|Scuarul|Podul|Cheiul|Fundacul|Rondul|Autostrada")
TYPED = re.compile(rf"^({STREET_TYPES}) \S")
LEADING_TYPE = [(re.compile(p + r"\s+", re.I), t + " ") for p, t in [
    (r"^str(ada|\.)", "Strada"), (r"^(bulevardul|bd\.?|b-dul|blvd\.?|bdul\.?)", "Bulevardul"), (r"^cal(ea|\.)", "Calea"),
    (r"^[sș]os(eaua|\.)", "Șoseaua"), (r"^al(eea|ee|\.)", "Aleea"), (r"^intr(area|are|\.)", "Intrarea"),
    (r"^pia[tț]a", "Piața"), (r"^pia[tț]eta", "Piațeta"), (r"^drum(ul)?", "Drumul"), (r"^spl(aiul|\.)", "Splaiul"),
    (r"^fund[aă]tura", "Fundătura"), (r"^pasaj(ul)?", "Pasajul"), (r"^prel(ungirea|\.)", "Prelungirea"),
    (r"^scuarul", "Scuarul"), (r"^pod(ul)?", "Podul"), (r"^autostrada", "Autostrada")]]
# Descriptions somebody typed into the name of an unnamed path, not names of streets.
NOT_A_NAME = re.compile(r"parc(are|ing)|acces|privat|pieton|interioar|terminal|aprovizionare|cimitir|metrou|"
                        r"temporar|entrance|exit|\bhala\b|poarta|statie|studiu|anulat", re.I)
ABBREVIATIONS = {
    "dr": "doctor", "gen": "general", "col": "colonel", "lt": "locotenent", "slt": "sublocotenent", "mr": "maior",
    "cpt": "capitan", "cap": "capitan", "sg": "sergent", "serg": "sergent", "sold": "soldat", "av": "aviator",
    "ing": "inginer", "prof": "profesor", "arh": "arhitect", "plt": "plutonier", "fr": "fruntas", "sf": "sfantul",
    "mj": "major", "maj": "major"}
OPTIONAL_WORDS = set(ABBREVIATIONS.values()) | set(
    "strada bulevardul calea soseaua aleea intrarea piata drumul splaiul prelungirea erou medic voievod "
    "de la cel cea lui si".split())


# Common words that some objects in OSM have without diacritics; the result is shown to people.
SPELLING = {"Piata": "Piața", "Scoala": "Școala", "Gradinita": "Grădinița", "Statia": "Stația", "Soseaua": "Șoseaua",
            "Primaria": "Primăria", "Politia": "Poliția", "Sectia": "Secția", "Sfantul": "Sfântul", "Sfanta": "Sfânta",
            "Bucuresti": "București", "Gradina": "Grădina"}


def clean(name):
    # OSM still holds some ş/ţ with a cedilla; Romanian uses the comma below.
    name = unicodedata.normalize("NFC", name).translate(str.maketrans("ŞşŢţ", "ȘșȚț"))
    name = re.sub(r"[„”“\"«»]", "", name).replace("`", "'").replace("’", "'")
    name = re.sub(r"\s+", " ", name).strip(" ,;.-")
    return re.sub(r"\b(" + "|".join(SPELLING) + r")\b", lambda m: SPELLING[m.group()], name)


def clean_street(name):
    """Returns (name, old name written in brackets or None)."""
    old = None
    bracket = re.search(r"\s*\((?:fost[aă]?\s+)?([^)]*)\)", name)
    if bracket:
        old = clean(bracket.group(1)) if "fost" in bracket.group(0) else None
        name = name[:bracket.start()] + name[bracket.end():]
    name = clean(name)
    for pattern, replacement in LEADING_TYPE:
        name, count = pattern.subn(replacement, name, count=1)
        if count:
            break
    return name[:1].upper() + name[1:], old


# A street and a house number, as in "Strada Lacul Plopului 7", but not "Strada Anul 1821". The way to a
# house is sometimes named like this, and the street of a building sometimes written like this.
HOUSE_IN_NAME = re.compile(r"^(.*?[^\W\d_]{2}\.?),?\s*(?:\bnr\.?|\bnum[aă]rul)?\s*"
                           r"\b(?<!sector )(\d{1,3}[a-z]?(?:-\d{1,3}[a-z]?)?)$", re.I)


def plain(text):
    text = unicodedata.normalize("NFD", text.lower())
    return "".join(c for c in text if not unicodedata.combining(c))


def words(name):
    return [ABBREVIATIONS.get(w, w) for w in re.findall(r"[a-z0-9]+", plain(name))]


def strict_key(name):
    return " ".join(sorted(words(name)))


def loose_key(name):
    return " ".join(sorted(w for w in words(name) if w not in OPTIONAL_WORDS)) or strict_key(name)


def same_type(a, b):
    """"Intrarea Solca" is a side street of "Strada Solca", not another way to write it."""
    a, b = a.split()[0], b.split()[0]
    return a == b or a not in STREET_TYPES.split("|") or b not in STREET_TYPES.split("|")


def close_enough(a, b):
    """At most two single-letter edits between two loose keys of the same street spelled twice."""
    if abs(len(a) - len(b)) > 2 or min(len(a), len(b)) < 6:
        return False
    row = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        previous, row[0] = row[0], i
        for j, cb in enumerate(b, 1):
            previous, row[j] = row[j], min(row[j] + 1, row[j - 1] + 1, previous + (ca != cb))
    return row[-1] <= 2


# --- streets ------------------------------------------------------------------------------------

# Half of the usual width between façades' kerbs, so that a pin on the pavement of a boulevard is
# still on the boulevard. In half metres.
HALF_WIDTH = {"motorway": 24, "trunk": 22, "primary": 20, "secondary": 17, "tertiary": 13, "unclassified": 9,
              "residential": 9, "living_street": 9, "road": 9, "pedestrian": 10, "construction": 9, "busway": 9}
RANK = {"motorway": 5, "trunk": 6, "primary": 6, "secondary": 5, "tertiary": 4, "unclassified": 3, "residential": 3,
        "living_street": 3, "road": 3, "pedestrian": 3, "construction": 2}
MINOR = {"service", "footway", "path", "track", "steps", "construction", "busway", "pedestrian"}
MERGE_METRES = 500.0
ATTACH_METRES = 800.0
DRIVEWAY_METRES = 1500.0  # the drawn part of a street may end long before the house


class Street:
    def __init__(self, name):
        self.name = name
        self.aliases = {}  # name -> True when it is an old name
        self.lines = []  # (half width, rank, [xy, ...])
        self.numbers = []  # (low, suffix, high, high suffix, x, y)

    def distance(self, x, y):
        best = min((segment_distance(x, y, *a, *b) for _, _, line in self.lines for a, b in zip(line, line[1:])),
                   default=1e9)
        return best if self.lines else min(math.hypot(x - n[4], y - n[5]) for n in self.numbers)


def cut_to_city(points, sectors):
    """Splits a line where it crosses the city limit and returns the inside pieces."""
    pieces, current = [], []
    previous, previous_inside = None, False
    for point in points:
        inside = sectors.at(*point) > 0
        if previous is not None and inside != previous_inside:
            low, high = previous, point  # low stays on the side of `previous`
            for _ in range(24):
                middle = ((low[0] + high[0]) / 2, (low[1] + high[1]) / 2)
                if (sectors.at(*middle) > 0) == previous_inside:
                    low = middle
                else:
                    high = middle
            current.append(low if previous_inside else high)
            if previous_inside:
                pieces.append(current)
                current = []
        if inside:
            current.append(point)
        previous, previous_inside = point, inside
    pieces.append(current)
    return [p for p in pieces if len(p) > 1]


def densify(points, step):
    result = []
    for (ax, ay), (bx, by) in zip(points, points[1:]):
        n = max(1, int(math.hypot(bx - ax, by - ay) // step))
        result += [(ax + (bx - ax) * i / n, ay + (by - ay) * i / n) for i in range(n)]
    return result + [points[-1]]


def cluster(items, points_of, limit):
    """Groups items whose points come within `limit` metres of each other."""
    groups = []
    for item in items:
        points = points_of(item)
        near, far = [], []
        for group in groups:
            close = any(math.hypot(px - qx, py - qy) <= limit for px, py in points for qx, qy in group[1])
            (near if close else far).append(group)
        merged = ([item], list(points))
        for group in near:
            merged = (group[0] + merged[0], group[1] + merged[1])
        groups = far + [merged]
    return [group[0] for group in groups]


def build_streets(osm, sectors):
    by_name = defaultdict(list)
    for way in osm["elements"]:
        tags = way["tags"]
        highway = tags["highway"].removesuffix("_link")
        if highway not in HALF_WIDTH and highway not in MINOR:
            continue
        name, old = clean_street(tags["name"])
        if NOT_A_NAME.search(name) or not re.search(r"[^\W\d_]{3}", name):
            continue
        if not TYPED.match(name) and (highway in MINOR or re.search(r"\d", name)):
            continue
        xy = [to_xy(p["lon"], p["lat"]) for p in way["geometry"]]
        for piece in cut_to_city(xy, sectors):
            by_name[name].append((tags, highway, piece, old))

    # "Magnolia" next to "Strada Magnolia" is the same street with the type left out.
    typed = {loose_key(n): n for n in sorted(by_name) if TYPED.match(n)}
    for name in [n for n in by_name if not TYPED.match(n) and loose_key(n) in typed]:
        by_name[typed[loose_key(name)]] += by_name.pop(name)

    keys = Counter(loose_key(n) for n in by_name)
    driveways = {n: match[1] for n in sorted(by_name) if (match := HOUSE_IN_NAME.match(n)) and keys[loose_key(match[1])]}

    streets = []
    for name in sorted(set(by_name) - set(driveways)):
        for group in cluster(by_name[name], lambda w: densify(w[2], 60.0), MERGE_METRES):
            street = Street(name)
            for tags, highway, piece, old in group:
                line = simplify(piece, 1.5)
                street.lines.append((HALF_WIDTH.get(highway, 6), RANK.get(highway, 2), line))
                if old:
                    street.aliases[old] = True
                for key, is_old in (("old_name", True), ("alt_name", False), ("official_name", False),
                                    ("short_name", False), ("loc_name", False), ("bridge:name", False)):
                    for value in re.split(r"\s*[;/]\s*", tags.get(key, "")):
                        alias = clean_street(value)[0] if value else ""
                        if len(plain(alias)) > 3 and strict_key(alias) != strict_key(name):
                            street.aliases.setdefault(alias, is_old)
            # The same alias with and without diacritics: keep the one that has them.
            spelled = {}
            for alias in sorted(street.aliases):
                spelled[strict_key(alias)] = alias
            street.aliases = {alias: street.aliases[alias] for alias in spelled.values()}
            streets.append(street)

    for name, base in driveways.items():
        for _, highway, piece, _ in by_name[name]:
            candidates = [(not same_type(base, s.name), min(s.distance(*p) for p in piece), i)
                          for i, s in enumerate(streets) if loose_key(s.name) == loose_key(base)]
            _, distance, index = min(candidates)
            if distance <= DRIVEWAY_METRES:
                streets[index].lines.append((HALF_WIDTH.get(highway, 6), 2, simplify(piece, 1.5)))
    return streets


def drop_fragments(streets, sectors):
    """A street of the next town whose last metres cross the city limit is not a street of the city."""
    def is_fragment(street):
        length = sum(math.dist(a, b) for _, _, line in street.lines for a, b in zip(line, line[1:]))
        return length < 40 and any(not sectors.at(x + dx, y + dy) for _, _, line in street.lines for x, y in line
                                   for dx, dy in ((-30, 0), (30, 0), (0, -30), (0, 30)))

    return [s for s in streets if s.numbers or not is_fragment(s)]


NUMBER = re.compile(
    r"^(?:nr\.?\s*)?(\d{1,4})\s*(bis\b|[A-Za-z]{1,2}\d{0,2}(?:\s*bis)?\b|/\s*\w{1,3}\b)?"
    r"(?:\s*-\s*(\d{1,4})\s*(bis\b|[A-Za-z]\d?\b)?)?", re.I)


def suffix(text):
    text = re.sub(r"\s+", "", text or "").upper()
    if not text:
        return ""
    return re.sub(r"BIS$", " bis", text)


def parse_numbers(text):
    """'49-53' -> [(49, '', 53, '')], '5 A; 7' -> [(5, 'A', 0, ''), (7, '', 0, '')]"""
    result = []
    for part in re.split(r"[;,]", clean(text)):
        match = NUMBER.match(part.strip())
        if not match or int(match.group(1)) == 0:
            continue  # "bloc 9", "km 9", "Casa 3": not a street number
        low, high = int(match.group(1)), int(match.group(3) or 0)
        if suffix(match.group(2)) in ("BL", "SC", "ET", "AP", "AL"):
            match_suffix = ""  # "5 bl. A" is number 5
        else:
            match_suffix = suffix(match.group(2))
        if low < high <= low + 100:
            result.append((low, match_suffix, high, suffix(match.group(4))))
        else:
            result.append((low, match_suffix, 0, ""))
    return result


def attach_addresses(tsv, streets, sectors, stats):
    exact, strict, loose = defaultdict(list), defaultdict(list), defaultdict(list)
    for street in streets:
        exact[street.name].append(street)
        for name in [street.name, *street.aliases]:
            strict[strict_key(name)].append(street)
            loose[loose_key(name)].append(street)

    grid = defaultdict(set)
    for index, street in enumerate(streets):
        for _, _, line in street.lines:
            for x, y in densify(line, 60.0):
                grid[int(x // 200), int(y // 200)].add(index)

    unplaced = defaultdict(list)
    for row in csv.DictReader(io.StringIO(tsv), delimiter="\t"):
        x, y = to_xy(float(row["@lon"]), float(row["@lat"]))
        written = row["addr:street"] or row["addr:place"]
        if not sectors.at(x, y):
            continue
        stats["address objects in the city"] += 1
        name, number = clean_street(written)[0], row["addr:housenumber"]
        if name not in exact and (match := HOUSE_IN_NAME.match(name)):
            name, number = match[1], match[2]  # "Ion Mihalache 335", number "16": building 16 at number 335
        numbers = parse_numbers(number)
        if not written or not numbers:
            stats["  without a street or a usable number"] += 1
            continue
        found = None
        for table, key in ((exact, name), (strict, strict_key(name)), (loose, loose_key(name))):
            candidates = [s for s in table.get(key, ()) if same_type(name, s.name)]
            if candidates:
                distance, index = min((s.distance(x, y), i) for i, s in enumerate(candidates))
                if distance <= ATTACH_METRES:
                    found = candidates[index]
                    break
        if found is None:
            # Same street spelled in two ways: accept only a neighbour.
            key = loose_key(name)
            cx, cy = int(x // 200), int(y // 200)
            around = {i for dx in (-1, 0, 1) for dy in (-1, 0, 1) for i in grid[cx + dx, cy + dy]}
            for index in sorted(around):
                other = loose_key(streets[index].name)
                if not same_type(name, streets[index].name):
                    continue
                if (close_enough(key, other) or set(key.split()) >= set(other.split()) or
                        set(other.split()) >= set(key.split())) and streets[index].distance(x, y) <= 150:
                    found = streets[index]
                    stats["  attached to a neighbour with a similar name"] += 1
                    break
        for number in numbers:
            (found.numbers if found else unplaced[name]).append((*number, x, y))

    for name in sorted(unplaced):
        for group in cluster(unplaced[name], lambda n: [(n[4], n[5])], MERGE_METRES):
            if TYPED.match(name) and len(group) >= 2 and re.search(r"[^\W\d_]{3}", name.split(" ", 1)[1]):
                street = Street(name)  # numbers but no drawn street
                street.numbers = group
                streets.append(street)
                stats["  on a street that is not drawn in OSM"] += len(group)
            else:
                stats["  dropped, street unknown"] += len(group)

    for street in streets:
        kept = []
        for number in sorted(street.numbers):
            if not any(number[:4] == other[:4] and math.hypot(number[4] - other[4], number[5] - other[5]) < 25
                       for other in kept[-12:]):
                kept.append(number)
        street.numbers = kept


# --- landmarks ----------------------------------------------------------------------------------

# code, importance, words put in front of a bare name, groups within this many metres are one place
CATEGORIES = {
    "metro": (1, 95, "Stația de metrou", 700), "rail": (2, 85, "Gara", 700), "mall": (3, 80, "", 300),
    "park": (4, 75, "", 600), "hospital": (5, 75, "", 300), "neighbourhood": (6, 80, "", 1500),
    "square": (7, 80, "", 400), "market": (8, 70, "", 300), "university": (9, 60, "", 200),
    "townhall": (10, 70, "", 200), "stadium": (11, 65, "", 300), "museum": (12, 60, "", 200),
    "theatre": (13, 60, "", 200), "cemetery": (14, 60, "Cimitirul", 400), "lake": (15, 60, "", 800),
    "busstation": (16, 60, "", 300), "school": (17, 50, "", 200), "stop": (18, 45, "Stația", 700),
    "police": (19, 45, "", 100), "courthouse": (20, 50, "", 200), "church": (21, 40, "", 100),
    "library": (22, 40, "", 100), "firestation": (23, 40, "", 100), "kindergarten": (24, 30, "", 100),
    "residential": (25, 40, "", 500), "sports": (26, 35, "", 200)}


def label_of(category, name):
    """"Titan" the metro station becomes "Stația de metrou Titan"; "Gara Obor" stays as it is."""
    prefix = CATEGORIES[category][2]
    return f"{prefix} {name}" if prefix and not plain(name).startswith(plain(prefix)[:5].strip()) else name


def category_of(tags):
    amenity, leisure, railway, place = (tags.get(k, "") for k in ("amenity", "leisure", "railway", "place"))
    if railway in ("station", "halt"):
        return "metro" if tags.get("station") == "subway" or tags.get("subway") == "yes" else "rail"
    if railway == "tram_stop" or tags.get("highway") == "bus_stop" or "public_transport" in tags:
        # Metro and railway platforms repeat the station; the station itself is already in the list.
        rail = tags.get("subway") == "yes" or tags.get("train") == "yes" or railway in ("stop", "platform")
        return None if rail and railway != "tram_stop" and tags.get("tram") != "yes" else "stop"
    if place in ("neighbourhood", "suburb", "quarter"):
        return "neighbourhood"
    simple = {"school": "school", "college": "school", "kindergarten": "kindergarten", "hospital": "hospital",
              "university": "university", "marketplace": "market", "townhall": "townhall", "police": "police",
              "fire_station": "firestation", "theatre": "theatre", "library": "library", "courthouse": "courthouse",
              "place_of_worship": "church", "bus_station": "busstation"}
    if amenity in simple:
        return simple[amenity]
    if place == "square":
        return "square"
    if tags.get("shop") == "mall":
        return "mall"
    if tags.get("tourism") == "museum":
        return "museum"
    if leisure in ("park", "garden", "nature_reserve") or tags.get("tourism") == "zoo":
        return "park"
    if leisure == "stadium":
        return "stadium"
    if leisure == "sports_centre":
        return "sports"
    if tags.get("landuse") == "cemetery":
        return "cemetery"
    if tags.get("landuse") == "residential":
        return "residential"
    if tags.get("natural") == "water":
        return "lake"
    return None


GENERIC = {"scoala", "gradinita", "biserica", "parc", "parcul", "piata", "fantana", "sala sport", "sala de sport",
           "mini market", "politia", "biblioteca", "cimitir", "teren sport", "baza sportiva"}
MUST_START = {
    "sports": r"Baz|Complex|Sal|Patin|Aren|Stadion|Club|Teren", "kindergarten": r"Gr[aă]dini[tț]a",
    "market": r"(Mini )?(Pia[tț]|T[aâ]rg|Hal|Complex|Bazar)", "lake": r"Lac|Balt|Delt|D[aâ]mbovi[tț]a|Colentina",
    "library": r"Bibliotec|Sediul"}


def build_zones(osm):
    """Neighbourhood names, used only to tell apart two streets with one name in one sector."""
    zones = []
    for element in osm["elements"]:
        if element["tags"].get("place") in ("suburb", "quarter"):
            point = element.get("center", element)
            zones.append((clean(element["tags"]["name"]), *to_xy(point["lon"], point["lat"])))
    return zones


def build_landmarks(osm, streets, sectors):
    found = defaultdict(list)
    for element in osm["elements"]:
        tags = element["tags"]
        point = element.get("center", element)
        x, y = to_xy(point["lon"], point["lat"])
        category = category_of(tags)
        sector = sectors.at(x, y)
        if category is None or not sector:
            continue
        name = clean(tags["name"])
        aliases = [clean(a) for key in ("alt_name", "official_name", "short_name", "old_name", "loc_name")
                   for a in tags.get(key, "").split(";") if a.strip()]
        # "Parcul Regele Mihai I Al României (Herăstrău)" is called "Parcul Herăstrău" by everybody.
        if known_as := re.fullmatch(r"(\w+) .*\(((?!Fost)[A-ZĂÂÎȘȚ][^()]+)\)", name):
            if plain(known_as[1]) in GENERIC:
                aliases.append(f"{known_as[1]} {known_as[2]}")
        if category == "metro":
            name = re.sub(r" [12]$", "", name)
        if category == "rail":
            name = next((a for a in [name, *aliases] if a.startswith("Gara ")), name)
            aliases.append(clean(tags["name"]))
            name = re.sub(r" (h|PO|Haltă|Gr\. Călători)$", "", name)
        if category == "stop":
            name = re.sub(r"^P&R |\s*-\s*(urcare|cobor[aâ]re).*$|^Sta[tț]ia ", "", name)
            for short, full in (("Bd", "Bulevardul"), ("Str", "Strada"), ("[SȘ]os", "Șoseaua"), ("Cal", "Calea")):
                name = re.sub(rf"\b{short}\.\s*", full + " ", name)
        if category in MUST_START and not re.match(MUST_START[category], name):
            continue
        if len(re.findall(r"[^\W_]", name)) < 3 or plain(name) in GENERIC or name.startswith("Depoul "):
            continue
        importance = CATEGORIES[category][1] + (10 if "wikidata" in tags or "wikipedia" in tags else 0)
        found[category, name].append((x, y, importance, aliases, element["type"] != "node"))

    street_places = defaultdict(list)
    for street in streets:
        street_places[strict_key(street.name)].append(street)

    landmarks = []
    for (category, name) in sorted(found):
        code, _, _, limit = CATEGORIES[category]
        for group in cluster(found[category, name], lambda p: [(p[0], p[1])], limit):
            # The centre of the drawn outline when there is one, else the most central point.
            points = [p for p in group if p[4]] or group
            x, y = min(((sum(math.hypot(p[0] - q[0], p[1] - q[1]) for q in points), p[0], p[1])
                        for p in points))[1:]
            label = label_of(category, name)
            if any(s.distance(x, y) < 400 for s in street_places.get(strict_key(label), ())):
                continue  # "Piața Unirii" is already there as a street
            aliases = sorted({a for p in group for a in p[3] if plain(a) not in (plain(name), plain(label))})
            landmarks.append((label, code, max(p[2] for p in group), aliases, x, y))
    return landmarks


def closed_rings(element, inner):
    """The outer outlines of a way or a multipolygon relation, or its holes, in metres."""
    if element["type"] == "way":
        parts = [] if inner else [[to_xy(p["lon"], p["lat"]) for p in element.get("geometry", [])]]
    else:
        parts = [[to_xy(p["lon"], p["lat"]) for p in m["geometry"]] for m in element.get("members", [])
                 if m["type"] == "way" and (m.get("role") == "inner") == inner and "geometry" in m]
    rings = []
    while parts:
        ring = parts.pop(0)
        while ring and ring[0] != ring[-1]:
            for i, part in enumerate(parts):
                if ring[-1] in (part[0], part[-1]):
                    ring = ring + (part if part[0] == ring[-1] else part[::-1])[1:]
                    parts.pop(i)
                    break
            else:
                ring = []  # open outline: broken in the source
        if len(ring) > 3:
            rings.append(ring)
    return rings


def size_of(ring):
    return abs(sum(a[0] * b[1] - b[0] * a[1] for a, b in zip(ring, ring[1:]))) / 2


def contains(ring, x, y):
    inside = False
    for (ax, ay), (bx, by) in zip(ring, ring[1:]):
        if (ay > y) != (by > y) and x < (bx - ax) * (y - ay) / (by - ay) + ax:
            inside = not inside
    return inside


def simplify_ring(ring):
    half = len(ring) // 2
    return simplify(ring[:half + 1], 5.0)[:-1] + simplify(ring[half:], 5.0)


def build_areas(osm, sectors):
    """Parks, cemeteries and lakes, for a pin that is far from any street: the outline, then its
    holes, such as the islands in a lake."""
    areas = []
    for element in osm["elements"]:
        name = clean(element["tags"]["name"])
        category = category_of(element["tags"])
        if plain(name) in GENERIC or category in MUST_START and not re.match(MUST_START[category], name):
            continue
        if name == "Dâmbovița":
            continue  # its quays are streets
        holes = [hole for hole in closed_rings(element, inner=True) if size_of(hole) >= 500]
        for ring in closed_rings(element, inner=False):
            # Closer than 30 m to its edge the street wins, so tiny areas would never be used.
            if size_of(ring) >= 5000 and any(sectors.at(*p) for p in ring):
                rings = [simplify_ring(r) for r in [ring] + [hole for hole in holes if contains(ring, *hole[0])]]
                if len(rings[0]) > 3:
                    areas.append((size_of(ring), label_of(category, name), [r for r in rings if len(r) > 3]))
    return [(name, rings) for _, name, rings in sorted(areas)]  # smallest first: the lake in the park


# --- output -------------------------------------------------------------------------------------


class Writer:
    """Little binary writer: unsigned LEB128 integers (BinaryReader.Read7BitEncodedInt), zigzag for
    signed ones, strings as length plus UTF-8. Positions are 1e-5 degrees as steps from the previous."""

    def __init__(self):
        self.data = bytearray()

    def uint(self, value):
        while value > 127:
            self.data.append(value & 127 | 128)
            value >>= 7
        self.data.append(value)

    def int(self, value):
        self.uint(value << 1 if value >= 0 else (-value << 1) - 1)

    def text(self, value):
        encoded = value.encode()
        self.uint(len(encoded))
        self.data += encoded

    def points(self, points, scale, start=(0, 0)):
        lat0, lon0 = start
        for lon, lat in points:
            lat, lon = round(lat * scale), round(lon * scale)
            self.int(lat - lat0)
            self.int(lon - lon0)
            lat0, lon0 = lat, lon
        return lat0, lon0


def sectors_of(street, sectors, length):
    """The sectors a street really runs through, not those it only touches at a crossing."""
    metres = Counter()
    for _, _, line in street.lines:
        for a, b in zip(line, line[1:]):
            steps = max(1, int(math.dist(a, b) // 20))
            for i in range(steps):
                t = (i + 0.5) / steps
                metres[sectors.at(a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t)] += math.dist(a, b) / steps
    metres.pop(0, None)
    if not metres:
        return {sectors.at(*number[4:6]) for number in street.numbers}
    main = max(sorted(metres), key=metres.get)
    return {n for n, m in metres.items() if n == main or m >= max(50, 0.05 * length)}


def degrees(points):
    return [(x / KX, y / KY) for x, y in points]


def write(path, timestamp, sectors, streets, landmarks, zones, areas):
    out = Writer()
    out.data += b"CIVPLACES"
    out.uint(FORMAT_VERSION)
    out.text(timestamp)
    out.text(max(sectors.versions))

    # 1e-6 degrees (about 10 cm) for the official borders; every vertex is kept.
    for number in sorted(sectors.rings):
        out.uint(number)
        out.uint(len(sectors.rings[number]))
        for ring in sectors.rings[number]:
            out.uint(len(ring))
            out.points(ring, 1e6)

    suffixes = sorted({s for street in streets for n in street.numbers for s in (n[1], n[3])})
    suffix_index = {s: i for i, s in enumerate(suffixes)}
    out.uint(len(suffixes))
    for value in suffixes:
        out.text(value)
    zone_names = sorted({z[0] for z in zones})
    out.uint(len(zone_names))
    for value in zone_names:
        out.text(value)

    out.uint(len(streets))
    last = (4443000, 2610000)
    for street in streets:
        out.text(street.name)
        out.uint(len(street.aliases))
        for alias in sorted(street.aliases):
            out.uint(int(street.aliases[alias]))
            out.text(alias)
        length = sum(math.hypot(b[0] - a[0], b[1] - a[1]) for _, _, line in street.lines for a, b in zip(line, line[1:]))
        rank = max((r for _, r, _ in street.lines), default=3)
        # 0-100: a residential lane of 100 m gets about 20, a boulevard across the city about 100.
        importance = min(100, round(rank * 6 + 12 * math.log10(max(length, 30) / 30) + 6 * math.log10(1 + len(street.numbers))))
        out.uint(importance)
        out.uint(sum(1 << (number - 1) for number in sectors_of(street, sectors, length)))
        middle = (street.lines[0][2][0] if street.lines else street.numbers[0][4:6])
        zone = min(zones, key=lambda z: (math.hypot(z[1] - middle[0], z[2] - middle[1]), z[0]))[0]
        out.uint(zone_names.index(zone))
        out.uint(len(street.lines))
        for half_width, _, line in street.lines:
            out.uint(half_width)
            out.uint(len(line))
            last = out.points(degrees(line), 1e5, last)
        out.uint(len(street.numbers))
        low = 0
        for number in street.numbers:
            out.uint(number[0] - low)
            low = number[0]
            out.uint(suffix_index[number[1]])
            out.uint(number[2] - number[0] if number[2] else 0)
            if number[2]:
                out.uint(suffix_index[number[3]])
            last = out.points(degrees([number[4:6]]), 1e5, last)

    out.uint(len(landmarks))
    last = (4443000, 2610000)
    for label, code, importance, aliases, x, y in landmarks:
        out.text(label)
        out.uint(code)
        out.uint(importance)
        out.uint(len(aliases))
        for alias in aliases:
            out.text(alias)
        last = out.points(degrees([(x, y)]), 1e5, last)

    out.uint(len(areas))
    for name, rings in areas:
        out.text(name)
        out.uint(len(rings))
        for ring in rings:
            out.uint(len(ring))
            last = out.points(degrees(ring), 1e5, last)

    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with open(path, "wb") as file:
        file.write(gzip.compress(bytes(out.data), 9, mtime=0))
    return len(out.data), os.path.getsize(path)


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    default = os.path.join(here, "..", "Civiti.Infrastructure", "Services", "Places", "Data", "bucharest-places.bin.gz")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cache", required=True, help="folder for the downloaded files; empty = download again")
    parser.add_argument("--out", default=os.path.normpath(default))
    options = parser.parse_args()

    download(options.cache)

    def load(name):
        with open(os.path.join(options.cache, name), encoding="utf-8") as file:
            return file.read()

    street_json, landmark_json = json.loads(load("osm-streets.json")), json.loads(load("osm-landmarks.json"))
    timestamp = min(d["osm3s"]["timestamp_osm_base"] for d in (street_json, landmark_json))
    sectors = Sectors(json.loads(load("ancpi-sectors.geojson")))

    stats = Counter()
    streets = build_streets(street_json, sectors)
    drawn = len(streets)
    attach_addresses(load("osm-addresses.tsv"), streets, sectors, stats)
    streets = drop_fragments(streets, sectors)
    landmarks = build_landmarks(landmark_json, streets, sectors)
    zones = build_zones(landmark_json)
    areas = build_areas(json.loads(load("osm-areas.json")), sectors)
    raw, packed = write(options.out, timestamp, sectors, streets, landmarks, zones, areas)

    for key, value in stats.items():
        print(f"{key}: {value}")
    print(f"streets: {len(streets)} ({drawn} drawn), names: {len({s.name for s in streets})}")
    print(f"line points: {sum(len(l[2]) for s in streets for l in s.lines)}")
    print(f"house numbers kept: {sum(len(s.numbers) for s in streets)}")
    print(f"landmarks: {len(landmarks)}, areas: {len(areas)}")
    print(f"OSM data from {timestamp}, sector polygons from {max(sectors.versions)}")
    print(f"{options.out}: {packed} bytes, {raw} unpacked")


if __name__ == "__main__":
    main()
