#!/bin/bash
set -euo pipefail

task_native="$(cd -- "$(dirname -- "$0")" && pwd)"
task_root="$(cd -- "$task_native/../.." && pwd)"
task_output=''
task_cache="$task_root/.cache"
while [[ $# -gt 0 ]]; do
    case "$1" in
        --output|--cache)
            [[ $# -ge 2 ]] || { printf 'Missing value for %s\n' "$1" >&2; exit 2; }
            if [[ "$1" == --output ]]; then task_output="$2"; else task_cache="$2"; fi
            shift 2 ;;
        -h|--help)
            printf '%s\n' 'Usage: Mac/Native/build.sh [--output /path/DeskSwitch-Mac-Native.zip] [--cache /path/cache]'
            exit 0 ;;
        *) printf 'Unknown argument: %s\n' "$1" >&2; exit 2 ;;
    esac
done
[[ "$(uname -s)" == Darwin ]] || { printf '%s\n' 'Build requires macOS and Xcode command-line tools.' >&2; exit 1; }
command -v python3 >/dev/null || { printf '%s\n' 'Build requires Python 3.' >&2; exit 1; }
xcrun --find swiftc >/dev/null
# Python.org installations may have no default certificate bundle on macOS.
# Use the system CA file while preserving explicitly configured certificate paths.
if [[ -z "${SSL_CERT_FILE:-}" && -z "${SSL_CERT_DIR:-}" && -r /etc/ssl/cert.pem ]]; then
    export SSL_CERT_FILE=/etc/ssl/cert.pem
fi
mkdir -p "$task_root/dist" "$task_cache"
task_stage="$(mktemp -d "$task_root/dist/.native-build.XXXXXX")"
trap 'rm -rf -- "$task_stage"' EXIT
task_release="$task_stage/native"
task_app="$task_release/MSI DeskSwitch.app"
mkdir -p "$task_app/Contents/MacOS" "$task_app/Contents/Resources/Licenses"

python3 - "$task_cache" "$task_stage" <<'PY'
import hashlib
from pathlib import Path
import sys
import tarfile
import urllib.request

cache, stage = map(Path, sys.argv[1:])
digest = '180f9d922fb41e5cf8334ab7902232110c4a31006094425393bbfbb7647d038b'
name = 'm1ddc-1.3.4.tar.gz'
url = 'https://github.com/waydabber/m1ddc/archive/refs/tags/v1.3.4.tar.gz'
archive_path = cache / name
data = archive_path.read_bytes() if archive_path.is_file() else urllib.request.urlopen(
    urllib.request.Request(url, headers={'User-Agent': 'MSI-DeskSwitch-build'}), timeout=120).read()
if hashlib.sha256(data).hexdigest() != digest:
    raise RuntimeError('SHA-256 mismatch: ' + name)
if not archive_path.is_file():
    archive_path.write_bytes(data)
with tarfile.open(archive_path, 'r:gz') as archive:
    for member in ['m1ddc-1.3.4/LICENSE',
                   'm1ddc-1.3.4/headers/avservice.h', 'm1ddc-1.3.4/headers/i2c.h',
                   'm1ddc-1.3.4/headers/ioregistry.h', 'm1ddc-1.3.4/headers/utils.h',
                   'm1ddc-1.3.4/sources/ioregistry.m', 'm1ddc-1.3.4/sources/i2c.m',
                   'm1ddc-1.3.4/sources/avservice.m', 'm1ddc-1.3.4/sources/m1ddc.m']:
        target = stage / member
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(archive.extractfile(member).read())
print('Verified pinned m1ddc 1.3.4 source archive.')
PY

printf '%s\n' 'Building m1ddc 1.3.4 for Apple Silicon / macOS 13+…'
xcrun clang -O2 -Wall -Werror -Wextra -fmodules \
    -target arm64-apple-macos13.0 \
    -I "$task_stage/m1ddc-1.3.4/headers" \
    "$task_stage/m1ddc-1.3.4/sources/ioregistry.m" \
    "$task_stage/m1ddc-1.3.4/sources/i2c.m" \
    "$task_stage/m1ddc-1.3.4/sources/avservice.m" \
    "$task_stage/m1ddc-1.3.4/sources/m1ddc.m" \
    -framework CoreDisplay \
    -o "$task_app/Contents/Resources/m1ddc"
chmod 755 "$task_app/Contents/Resources/m1ddc"
cp "$task_stage/m1ddc-1.3.4/LICENSE" "$task_app/Contents/Resources/Licenses/m1ddc-LICENSE"

python3 - "$task_app/Contents/Resources/m1ddc" <<'PY'
from pathlib import Path
import struct
import sys

binary = Path(sys.argv[1]).read_bytes()
header = struct.unpack_from('<IiiIIIII', binary)
if header[0] != 0xFEEDFACF or header[1] != 0x100000C:
    raise RuntimeError('Expected arm64 Mach-O m1ddc')
offset = 32
for _ in range(header[4]):
    command, size = struct.unpack_from('<II', binary, offset)
    if size < 8 or offset + size > len(binary):
        raise RuntimeError('Invalid Mach-O load command')
    if command in (0xC, 0x80000018, 0x8000001F, 0x20, 0x80000023):
        start = offset + struct.unpack_from('<I', binary, offset + 8)[0]
        dependency = binary[start:offset + size].split(b'\0', 1)[0].decode()
        if not dependency.startswith(('/usr/lib/', '/System/Library/')):
            raise RuntimeError('Non-system m1ddc dependency: ' + dependency)
    offset += size
print('Verified built m1ddc 1.3.4 architecture and system dependencies.')
PY

cp "$task_native/Info.plist" "$task_app/Contents/Info.plist"
cp "$task_root/LICENSE" "$task_app/Contents/Resources/Licenses/DeskSwitch-LICENSE"
cp "$task_root/THIRD_PARTY.md" "$task_app/Contents/Resources/Licenses/THIRD_PARTY.md"
printf '%s\n' 'Building MSI DeskSwitch for Apple Silicon / macOS 13+…'
xcrun swiftc -O -whole-module-optimization -parse-as-library \
    -target arm64-apple-macos13.0 \
    -framework AppKit -framework SwiftUI -framework Carbon -framework CoreAudio \
    "$task_native/Core.swift" "$task_native/Controller.swift" \
    "$task_native/HotKeys.swift" "$task_native/Keyboard.swift" \
    "$task_native/DeskSwitchApp.swift" "$task_native/GoXLR.swift" "$task_native/AudioOutput.swift" \
    "$task_native/HeadphonesOverlay.swift" \
    -o "$task_app/Contents/MacOS/MSI DeskSwitch"
xcrun swift "$task_native/make-icon.swift" "$task_stage/AppIcon.iconset"
/usr/bin/iconutil -c icns "$task_stage/AppIcon.iconset" -o "$task_app/Contents/Resources/AppIcon.icns"
/usr/bin/plutil -lint "$task_app/Contents/Info.plist"

# Keep the default ad-hoc designated requirement, bound to this build's code hash.
# Stable identity across updates requires Developer ID signing, not an identifier-only rule.
/usr/bin/codesign --force --sign - --identifier ru.w1zardz.msi-deskswitch.m1ddc \
    "$task_app/Contents/Resources/m1ddc"
/usr/bin/codesign --force --sign - --identifier ru.w1zardz.msi-deskswitch \
    "$task_app"
/usr/bin/codesign --verify --deep --strict "$task_app"
cp "$task_native/Install.command" "$task_release/Install.command"
cp "$task_native/README.md" "$task_release/README.md"
cp "$task_root/LICENSE" "$task_root/THIRD_PARTY.md" "$task_release/"
chmod 755 "$task_release/Install.command"

rm -rf -- "$task_root/dist/native"
mv "$task_release" "$task_root/dist/native"
if [[ -n "$task_output" ]]; then
    mkdir -p "$(dirname -- "$task_output")"
    /usr/bin/ditto -c -k --sequesterRsrc --keepParent "$task_root/dist/native" "$task_stage/DeskSwitch-Mac-Native.zip"
    mv -f "$task_stage/DeskSwitch-Mac-Native.zip" "$task_output"
    /usr/bin/shasum -a 256 "$task_output"
fi
printf 'Ready: %s\n' "$task_root/dist/native/MSI DeskSwitch.app"
