"""Draw the ground under Spokane's homes: heights, water and lot outlines for the dashboard's map.

`download` asks for elevation and water (USGS, public domain) and lot outlines (Washington's open parcel
layer) as bare geometry, never owners, addresses or parcel numbers. `build` works offline and checks the
cached downloads against the digests the committed files came from.
"""

import argparse
import json
import math
import struct
import zlib
from array import array
from concurrent.futures import ThreadPoolExecutor
from hashlib import file_digest
from operator import mul
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import urlopen

from parcels import LAYER, METERS_PER_DEGREE, NORTH, PAGE, SOUTH, WEST

# The square HomePlacement.cs puts homes on: 20 km a side, starting this far outside the parcel data.
MAP_M = 20_000
WEST_MARGIN_M, NORTH_MARGIN_M = 180, 480
SCALE = math.cos(math.radians((SOUTH + NORTH) / 2))
MAP_WEST = WEST - WEST_MARGIN_M / (METERS_PER_DEGREE * SCALE)
MAP_NORTH = NORTH + NORTH_MARGIN_M / METERS_PER_DEGREE
MAP_EAST = MAP_WEST + MAP_M / (METERS_PER_DEGREE * SCALE)
MAP_SOUTH = MAP_NORTH - MAP_M / METERS_PER_DEGREE
BOUNDS = f"{MAP_WEST:.7f},{MAP_SOUTH:.7f},{MAP_EAST:.7f},{MAP_NORTH:.7f}"

ELEVATION = "https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer/exportImage"
WATER = "https://hydro.nationalmap.gov/arcgis/rest/services/nhd/MapServer"
# Large-scale areas and waterbodies: rivers, lakes and ponds, reservoirs.
WATER_LAYERS = {9: "FTYPE = 460", 12: "FTYPE IN (390, 436)"}
SIZE = 1024
# Heights are stored in steps this fine, above this level; map.js reads them back.
STEPS_PER_M, LOWEST_M = 8, 400
SMOOTHING = 2
# Lots are sorted into this many tiles a side, so the map draws only those on screen.
TILES = 32
LONGEST_M = 300
TOLERANCE_M = 0.9

RAW = {"elevation": "spokane-elevation.bsq", "water": "spokane-water.json", "lots": "spokane-lot-outlines.json"}
RAW_SHA256 = {
    "elevation": "0d74c14c8ae7b9f19f869ca56f1d0d32e197fb08d15b5085a41bb7cb2cdf5d8d",
    "water": "3a742bc2334712b2473b107ccd21aee0d2737da507555b722994942d16318fe6",
    "lots": "567bac325029a15c758ee7997a245917e04482ac97f887fde24781ff2baab137",
}


def fetch(url, **parameters):
    with urlopen(f"{url}?{urlencode(parameters)}", timeout=180) as response:
        return response.read()


def features(url, where, **extra):
    reply = json.loads(fetch(url, f="json", where=where, geometry=BOUNDS, inSR=4326, outSR=4326,
                             geometryType="esriGeometryEnvelope", spatialRel="esriSpatialRelIntersects",
                             **extra))
    if "error" in reply:
        raise ValueError(f"The service refused the query: {reply['error']}")
    return reply


def rings(url, where, page_size):
    """Every outline that touches the map, as [[longitude, latitude], ...], and nothing else about it."""
    expected = features(url, where, returnCountOnly="true")["count"]

    def page(offset):
        reply = features(url, where, outFields="OBJECTID", orderByFields="OBJECTID", geometryPrecision=6,
                         resultOffset=offset, resultRecordCount=page_size)
        return [item["geometry"]["rings"] if item.get("geometry") else [] for item in reply["features"]]

    with ThreadPoolExecutor(4) as workers:
        shapes = [shape for part in workers.map(page, range(0, expected, page_size)) for shape in part]
    if len(shapes) != expected:
        raise ValueError(f"Only {len(shapes):,} of {expected:,} outlines arrived")
    return [ring for shape in shapes for ring in shape]


def download(raw):
    raw.mkdir(parents=True, exist_ok=True)
    sources = {
        "elevation": lambda: fetch(ELEVATION, bbox=BOUNDS, bboxSR=4326, imageSR=4326, size=f"{SIZE},{SIZE}",
                                   pixelType="F32", interpolation="RSP_BilinearInterpolation", format="bsq",
                                   f="image"),
        "water": lambda: json.dumps([ring for layer, where in WATER_LAYERS.items()
                                     for ring in rings(f"{WATER}/{layer}/query", where, 500)]).encode(),
        "lots": lambda: json.dumps(rings(LAYER, "FIPS_NR='063'", PAGE)).encode(),
    }
    for name, source in sources.items():
        destination = raw / RAW[name]
        if destination.exists():
            print(f"{destination} is already cached")
            continue
        temporary = destination.with_suffix(".tmp")
        temporary.write_bytes(source())
        temporary.replace(destination)
        with destination.open("rb") as saved:
            print(f"{name}: {destination.stat().st_size:,} bytes, SHA-256 {file_digest(saved, 'sha256').hexdigest()}")


def meters(point):
    return ((point[0] - MAP_WEST) * METERS_PER_DEGREE * SCALE, (MAP_NORTH - point[1]) * METERS_PER_DEGREE)


def smoothed(heights):
    """The same ground without bumps too small to map, so height lines curve instead of jitter."""
    reach = 3 * SMOOTHING
    weights = [math.exp(-(i / SMOOTHING) ** 2 / 2) for i in range(-reach, reach + 1)]
    weights = [weight / sum(weights) for weight in weights]
    # One pass along the rows that also turns the picture on its side, twice.
    for _ in range(2):
        turned = []
        for row in range(SIZE):
            line = heights[row * SIZE:(row + 1) * SIZE]
            line = [line[0]] * reach + list(line) + [line[-1]] * reach
            turned.append([sum(map(mul, weights, line[i:i + len(weights)])) for i in range(SIZE)])
        heights = [value for column in zip(*turned) for value in column]
    return heights


def coverage(outlines):
    """The share of each pixel that is water, 0-255."""
    samples = 4
    total = [0.0] * (SIZE * SIZE)
    crossings = [[] for _ in range(SIZE * samples)]
    for outline in outlines:
        points = [(x * SIZE / MAP_M, y * SIZE * samples / MAP_M) for x, y in map(meters, outline)]
        for (x1, y1), (x2, y2) in zip(points, points[1:]):
            if y1 == y2:
                continue
            if y1 > y2:
                x1, y1, x2, y2 = x2, y2, x1, y1
            for line in range(max(0, math.ceil(y1 - 0.5)), min(len(crossings), math.ceil(y2 - 0.5))):
                crossings[line].append(x1 + (line + 0.5 - y1) * (x2 - x1) / (y2 - y1))
    for line, found in enumerate(crossings):
        found.sort()
        start = line // samples * SIZE
        for left, right in zip(found[::2], found[1::2]):
            left, right = max(0.0, left), min(float(SIZE), right)
            for column in range(int(left), min(SIZE, math.ceil(right))):
                total[start + column] += max(0.0, min(right, column + 1) - max(left, column)) / samples
    return bytes(min(255, round(value * 255)) for value in total)


def png(heights, water):
    """Red and blue are the height, coarse and fine, and green is water, as a picture any browser can load."""
    steps = [round((height - LOWEST_M) * STEPS_PER_M) for height in heights]
    rows = bytearray()
    for row in range(SIZE):
        line = bytearray(SIZE * 3)
        line[0::3] = bytes(step >> 8 for step in steps[row * SIZE:(row + 1) * SIZE])
        line[2::3] = bytes(step & 255 for step in steps[row * SIZE:(row + 1) * SIZE])
        line[1::3] = water[row * SIZE:(row + 1) * SIZE]
        rows.append(1)
        rows += line[:3] + bytes((line[i] - line[i - 3]) & 255 for i in range(3, len(line)))

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", SIZE, SIZE, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(bytes(rows), 9)) + chunk(b"IEND", b""))


def simplified(points):
    """The same line without the points that move it by less than TOLERANCE_M (Douglas-Peucker)."""
    keep, spans = {0, len(points) - 1}, [(0, len(points) - 1)]
    while spans:
        first, last = spans.pop()
        (x1, y1), (x2, y2) = points[first], points[last]
        length = math.dist(points[first], points[last])
        farthest, distance = first, TOLERANCE_M
        for i in range(first + 1, last):
            x, y = points[i]
            away = (abs((x2 - x1) * (y1 - y) - (x1 - x) * (y2 - y1)) / length if length
                    else math.dist(points[i], points[first]))
            if away > distance:
                farthest, distance = i, away
        if farthest != first:
            keep.add(farthest)
            spans += [(first, farthest), (farthest, last)]
    return [points[i] for i in sorted(keep)]


def segments(outlines):
    """Each edge once, in whole meters from the map's north-west corner, by tile."""
    found = set()
    for outline in outlines:
        points = [(round(x), round(y)) for x, y in map(meters, outline)][:-1]
        if not points:
            continue
        # Neighbors list a shared edge from different corners. Starting both at an extreme one lets most match.
        first = points.index(min(points))
        points = simplified(points[first:] + points[:first + 1])
        for start, end in zip(points, points[1:]):
            if start == end or not all(0 <= value <= MAP_M for value in (*start, *end)):
                continue
            (x1, y1), (x2, y2) = sorted((start, end))
            # Short pieces, so a line is never missing because its middle is in a tile off screen.
            pieces = math.ceil(math.dist((x1, y1), (x2, y2)) / LONGEST_M)
            cuts = [(x1 + round((x2 - x1) * i / pieces), y1 + round((y2 - y1) * i / pieces))
                    for i in range(pieces + 1)]
            found.update(zip(cuts, cuts[1:]))
    tiles = [[] for _ in range(TILES * TILES)]
    for (x1, y1), (x2, y2) in sorted(found):
        column = min(TILES - 1, (x1 + x2) * TILES // (2 * MAP_M))
        row = min(TILES - 1, (y1 + y2) * TILES // (2 * MAP_M))
        tiles[row * TILES + column].append((x1, y1, x2, y2))
    return tiles


def build(raw, output):
    for name, digest in RAW_SHA256.items():
        with (raw / RAW[name]).open("rb") as source:
            if file_digest(source, "sha256").hexdigest() != digest:
                raise ValueError(f"The cached {name} differs from what the committed files were built from")
    heights = array("f")
    # The service adds a mask of valid pixels after the heights.
    heights.frombytes((raw / RAW["elevation"]).read_bytes()[:SIZE * SIZE * 4])
    if not all(LOWEST_M < height < 2000 for height in heights):
        raise ValueError("The elevation has gaps")
    water = coverage(json.loads((raw / RAW["water"]).read_bytes()))
    picture = png(smoothed(heights), water)
    (output / "spokane-terrain.png").write_bytes(picture)

    # The number of lines in each tile, then every line as two points.
    tiles = segments(json.loads((raw / RAW["lots"]).read_bytes()))
    lines = b"".join(struct.pack("<4H", *line) for tile in tiles for line in tile)
    (output / "spokane-lots.bin").write_bytes(struct.pack(f"<{len(tiles)}I", *map(len, tiles)) + lines)
    print(f"Heights {min(heights):.0f}-{max(heights):.0f} m, {sum(water) / 255 / len(water):.1%} water, "
          f"picture {len(picture):,} bytes, {len(lines) // 8:,} lot lines ({len(zlib.compress(lines)):,} bytes sent)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("download", "build"))
    parser.add_argument("--output", type=Path, default=Path("cache"))
    arguments = parser.parse_args()
    if arguments.action == "download":
        download(Path("raw"))
    else:
        arguments.output.mkdir(parents=True, exist_ok=True)
        build(Path("raw"), arguments.output)


if __name__ == "__main__":
    main()
