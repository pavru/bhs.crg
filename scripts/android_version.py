"""Convert the product version to the Android release code."""

import re


def version_code(version):
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,3})(?:\.(?:0|[1-9][0-9]{0,2})){2}", version):
        raise ValueError(f"Invalid release version: {version}")
    major, minor, patch = map(int, version.split("."))
    code = major * 1_000_000 + minor * 1_000 + patch
    if not 1 <= code <= 2_100_000_000:
        raise ValueError(f"Invalid Android versionCode: {code}")
    return code
