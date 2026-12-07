"""Verify NetVid's .NET 10 single-file bundle contains no downloader executables."""
import struct
import sys
from pathlib import Path

SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
FORBIDDEN = {"yt-dlp.exe", "ffmpeg.exe", "ffprobe.exe", "deno.exe", "node.exe", "bun.exe", "qjs.exe"}

with Path(sys.argv[1]).open("rb") as bundle:
    apphost = bundle.read()
    signature = apphost.index(SIGNATURE)
    manifest, = struct.unpack_from("<q", apphost, signature - 8)
    if manifest <= 0:
        raise SystemExit("Expected a .NET single-file bundle")
    bundle.seek(manifest)
    major, minor, count = struct.unpack("<iii", bundle.read(12))
    if (major, minor) != (6, 0):
        raise SystemExit(f"Unsupported bundle manifest version {major}.{minor}")

    def read_string():
        length = 0
        for shift in range(0, 35, 7):
            value = bundle.read(1)[0]
            length |= (value & 127) << shift
            if value < 128:
                return bundle.read(length).decode("utf-8")
        raise ValueError("Invalid bundle string length")

    read_string()  # bundle identifier
    bundle.seek(40, 1)  # deps and runtimeconfig locations, followed by flags
    paths = []
    for _ in range(count):
        bundle.seek(25, 1)  # offset, size, compressed size and type
        paths.append(read_string())

    names = {path.replace(chr(92), "/").rsplit("/", 1)[-1].lower() for path in paths}
    disallowed = names & FORBIDDEN
    if disallowed or not {"netvid.dll", "core.dll", "system.private.corelib.dll"} <= names:
        raise SystemExit(f"Unexpected bundle entries: {sorted(disallowed)}")
    print(f"Verified {len(paths)} bundled entries: self-contained NetVid without downloader executables.")
