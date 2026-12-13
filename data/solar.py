"""Extract hourly Spokane irradiance from the public NSRDB CONUS HDF5 archive."""

from datetime import datetime, timedelta, timezone
from decimal import Decimal
from io import RawIOBase
from urllib.request import Request, urlopen

ARCHIVE = (
    "https://nrel-pds-nsrdb.s3.amazonaws.com/GOES/conus/v4.0.0/"
    "nsrdb_conus_irradiance_2021.h5"
)
ETAG = '"85b1920546ee86c8b22932d78af41be1-7861"'
ARCHIVE_SIZE = 2109942261534
SPOKANE_CELL = 239439
CELL_LATITUDE = 47.62
CELL_LONGITUDE = -117.53
FIVE_MINUTES_PER_HOUR = 12
HOURS = 365 * 24
START_UTC = datetime(2021, 1, 1, tzinfo=timezone.utc)


class PublicArchive(RawIOBase):
    """Seek without fetching the complete HDF5 file."""

    def __init__(self):
        super().__init__()
        self.position = 0

    def readable(self):
        return True

    def seekable(self):
        return True

    def tell(self):
        return self.position

    def seek(self, offset, whence=0):
        position = (0, self.position, ARCHIVE_SIZE)[whence] + offset
        if position < 0:
            raise ValueError("negative NSRDB archive offset")
        self.position = position
        return position

    def readinto(self, buffer):
        length = min(len(buffer), ARCHIVE_SIZE - self.position)
        if length <= 0:
            return 0
        first, last = self.position, self.position + length - 1
        request = Request(ARCHIVE, headers={"Range": f"bytes={first}-{last}", "If-Match": ETAG})
        with urlopen(request, timeout=90) as source:
            if (source.status != 206 or source.headers.get("ETag") != ETAG
                    or source.headers.get("Content-Range") != f"bytes {first}-{last}/{ARCHIVE_SIZE}"):
                raise ValueError("NSRDB archive did not return the requested pinned byte range")
            data = source.read(length)
        if len(data) != length:
            raise OSError("truncated NSRDB archive byte range")
        buffer[:length] = data
        self.position += length
        return length


def hourly_ghi(timestamps, readings):
    expected = HOURS * FIVE_MINUTES_PER_HOUR
    if len(timestamps) != expected or len(readings) != expected:
        raise ValueError("NSRDB: expected a complete non-leap year of five-minute readings")
    for index, raw_time in enumerate(timestamps):
        if datetime.fromisoformat(raw_time.decode("ascii")) != START_UTC + timedelta(minutes=5 * index):
            raise ValueError(f"NSRDB: invalid UTC timestamp at row {index + 1}")
    if any(not 0 <= value <= 1350 for value in readings):
        raise ValueError("NSRDB: missing or out-of-range irradiance")
    for start in range(0, expected, FIVE_MINUTES_PER_HOUR):
        hour = START_UTC + timedelta(hours=start // FIVE_MINUTES_PER_HOUR)
        total = sum(int(value) for value in readings[start:start + FIVE_MINUTES_PER_HOUR])
        mean = Decimal(total) / FIVE_MINUTES_PER_HOUR
        yield hour.strftime("%Y-%m-%dT%H:%M:%SZ"), f"{mean:.2f}"


def fetch():
    import h5py

    # The GHI dataset stores 2 MB chunks. A smaller HDF5 cache performs a separate remote
    # read for each selected value in the column.
    with PublicArchive() as handle, h5py.File(handle, "r", rdcc_nbytes=4 * 1024 * 1024) as remote:
        point = remote["meta"][SPOKANE_CELL]
        if (round(float(point["latitude"]), 4), round(float(point["longitude"]), 4)) != (
            CELL_LATITUDE, CELL_LONGITUDE
        ):
            raise ValueError("NSRDB: unexpected coordinates for the pinned Spokane grid cell")
        print(f"NSRDB cell {SPOKANE_CELL} at {CELL_LATITUDE:.5f}, {CELL_LONGITUDE:.5f}", flush=True)
        dataset = remote["ghi"]
        if dataset.attrs["units"] != "W/m2" or dataset.attrs["scale_factor"] != 1:
            raise ValueError("NSRDB: unexpected global horizontal irradiance units or scaling")
        return list(hourly_ghi(remote["time_index"][:], dataset[:, SPOKANE_CELL]))
