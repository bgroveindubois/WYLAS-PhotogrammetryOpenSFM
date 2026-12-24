"""Generate a fictional RTK image block from math only. No input imagery or measured coordinates."""
from pathlib import Path
from math import radians, sin, cos, sqrt, degrees
from struct import pack
import os
import sys
from hashlib import sha256
import json

runtime = Path(sys.executable).resolve().parent
dlls = os.add_dll_directory(str(runtime / "Library" / "bin"))
import cv2
import numpy as np
from PIL import Image
from PIL.TiffImagePlugin import IFDRational


def terrain_texture(rng):
    size = 3200
    plate = np.full((size, size), 116., np.float32)
    for edge, gain in [(140, 24), (430, 26), (1200, 34), (size, 18)]:
        noise = rng.standard_normal((edge, edge), dtype=np.float32)
        plate += gain * cv2.resize(noise, (size, size), interpolation=cv2.INTER_CUBIC)
    texture = cv2.cvtColor(np.clip(plate, 0, 255).astype('uint8'), cv2.COLOR_GRAY2RGB)
    for x, y, radius in rng.integers([0, 0, 4], [size, size, 32], size=(2400, 3)):
        color = tuple(int(i) for i in rng.integers(20, 235, 3))
        cv2.circle(texture, (x, y), radius, color, thickness=3)
    return texture


def image(texture, east, north, height):
    # Orthogonal nadir pinhole rays. Intersect the same smooth surface in every view.
    u = (np.arange(1200, dtype=np.float32) - 599.5) / 800.
    v = (449.5 - np.arange(900, dtype=np.float32)[:, None]) / 800.
    z = 0.
    for _ in range(9):
        x, y = east + u * (height - z), north + v * (height - z)
        z = 3.0 * np.sin(x * 0.095) * np.cos(y * 0.08) + 1.4 * np.cos((x + y) * 0.1)
    return cv2.remap(texture, 1600 + x * 20, 1600 - y * 20, cv2.INTER_LINEAR)


def position(east, north):
    # WGS84 curvature radii at a fictional origin on the zone 11 central meridian.
    latitude, longitude = 35., -117.
    phi = radians(latitude)
    e2 = 6.6943799901413165e-3
    v = 6378137 / sqrt(1 - e2 * sin(phi) ** 2)
    m = v * (1 - e2) / (1 - e2 * sin(phi) ** 2)
    return latitude + degrees(north / m), longitude + degrees(east / (v * cos(phi)))


def jpeg(path, rgb, number, latitude, longitude, altitude):
    def angles(value):
        minutes, micros = divmod(round(abs(value) * 3600 * 1000000), 60000000)
        whole, minutes = divmod(minutes, 60)
        return (IFDRational(whole, 1), IFDRational(minutes, 1), IFDRational(micros, 1000000))

    tags = Image.Exif()
    tags[0x010e] = "SYNTHETIC TEST IMAGE AND MOCK RTK ONLY"
    tags[0x010f], tags[0x0110], tags[0x0112] = "DJI", "M4E", 1
    tags[0x8825] = {1: "N", 2: angles(latitude), 3: "W", 4: angles(longitude),
                    5: 0, 6: IFDRational(round(altitude * 1000), 1000), 9: "A", 18: "WGS-84"}
    tags[0x8769] = {0x9003: f"2024:01:01 00:00:{number:02d}", 0x920a: IFDRational(12, 1), 0xa405: 24}
    xmp = f'''<x:xmpmeta xmlns:x="adobe:ns:meta/">
    <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
    <rdf:Description rdf:about="" xmlns:drone-dji="http://www.dji.com/drone-dji/1.0/"
        drone-dji:DroneModel="M4E" drone-dji:ProductName="DJI Matrice 4E" drone-dji:ImageSource="WideCamera"
        drone-dji:CameraSerialNumber="SYNTHETIC-COURSE-ONLY" drone-dji:GpsStatus="RTK" drone-dji:SurveyingMode="1"
        drone-dji:UTCAtExposure="2024-01-01T00:00:{number:02d}.000000" drone-dji:AltitudeType="RtkAlt"
        drone-dji:GpsLatitude="{latitude:+.10f}" drone-dji:GpsLongitude="{longitude:+.10f}"
        drone-dji:AbsoluteAltitude="{altitude:.3f}" drone-dji:RtkFlag="50"
        drone-dji:RtkStdLon="0.010" drone-dji:RtkStdLat="0.010" drone-dji:RtkStdHgt="0.015"
        drone-dji:GimbalYawDegree="0" drone-dji:GimbalPitchDegree="-90" drone-dji:GimbalRollDegree="0" />
    </rdf:RDF></x:xmpmeta>'''
    packet = b'http://ns.adobe.com/xap/1.0/\0' + xmp.encode("utf-8")
    Image.fromarray(rgb).save(path, quality=94, exif=tags,
                              extra=b'\xff\xe1' + pack('>H', len(packet) + 2) + packet)


def main():
    destination = Path(sys.argv[1])
    destination.mkdir(parents=True, exist_ok=False)
    cv2.setNumThreads(1)
    texture = terrain_texture(np.random.default_rng(51027))
    hashes = {}
    for row in range(3):
        for col in range(4):
            index = 1 + 4 * row + col
            east = (col - 1.5) * 14.
            north = (1 - row) * 12.
            height = 60.0 + 0.65 * ((row + col) % 3)
            path = destination / f"SYNTHETIC_{index:02d}.JPG"
            jpeg(path, image(texture, east, north, height), index, *position(east, north), 800 + height)
            hashes[path.name] = sha256(path.read_bytes()).hexdigest()
    with (destination.parent / 'synthetic-flight.json').open('x', encoding='utf-8') as output:
        json.dump(dict(synthetic=True, seed=51027, images=hashes), output, indent=2)
    print("Generated 12 synthetic frames. Every position, time and uncertainty is fictional.")


if __name__ == "__main__":
    main()
