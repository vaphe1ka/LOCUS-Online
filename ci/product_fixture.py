"""Generate an original four-second source archive for the product integration job."""
from io import BytesIO
from pathlib import Path
import math
import struct
import sys
import wave
import zipfile

directory = Path(sys.argv[1])
directory.mkdir(parents=True, exist_ok=True)
encoded = BytesIO()
with wave.open(encoded, "wb") as track:
    track.setparams((1, 2, 8000, 0, "NONE", ""))
    track.writeframes(b"".join(struct.pack("<h", int(4000 * math.sin(2 * math.pi * 220 * i / 8000)))
                               for i in range(32000)))

chart = """osu file format v14
[General]
Mode:1
AudioFilename:track.wav
PreviewTime:1000
[Metadata]
Title:LOCUS Migration Test
Artist:LOCUS
Creator:LOCUS
Version:Hard
[TimingPoints]
-50,500,4,0,0,100,1,0
2000,400,4,0,0,100,1,0
[HitObjects]
0,0,500,1,0
0,0,750,1,4
0,0,1000,1,8
0,0,1250,1,0
0,0,1500,1,0
0,0,1800,1,8
0,0,2200,1,0
0,0,2600,1,4
"""
with zipfile.ZipFile(directory / "source.osz", "w", zipfile.ZIP_DEFLATED) as archive:
    archive.writestr("chart.osu", chart)
    archive.writestr("track.wav", encoded.getvalue())
