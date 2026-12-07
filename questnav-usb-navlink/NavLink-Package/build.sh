#!/usr/bin/env bash
set -euo pipefail

PKG_NAME="NavLink-USB-Manager"
PKG_VERSION="1.0.0"
PKG_ARCH="aarch64"
IPK_FILE="${PKG_NAME}_${PKG_VERSION}_${PKG_ARCH}.ipk"

CORE_FILES=(
    "CONTROL/control"
    "data/etc/systemd/system/navlink.service"
    "data/opt/NavLink/NavLink.py"
    "data/opt/NavLink/bin/adb"
)

echo "=== Validating core runtime files ==="
for f in "${CORE_FILES[@]}"; do
    if [[ ! -f "$f" ]]; then
        echo "ERROR: Missing core file: $f" >&2
        exit 1
    fi
done

echo "=== Normalizing line endings and permissions dynamically ==="
# Strip CRLF from all text/script files (skips binaries like adb and .png automatically)
while IFS= read -r -d '' f; do
    case "$f" in
        *.png|*.jpg|*.ico|*/bin/adb) continue ;;
    esac
    tr -d '\r' < "$f" > "${f}.tmp" && mv "${f}.tmp" "$f"
    chmod 644 "$f"
done < <(find CONTROL data -type f -print0)

# Ensure CONTROL/control always ends with a newline
[[ -n "$(tail -c 1 CONTROL/control)" ]] && printf '\n' >> CONTROL/control

# Restore +x on all CONTROL hook scripts and anything inside a bin/ directory
find CONTROL -type f ! -name "control" -exec chmod 755 {} +
find data -path "*/bin/*" -type f -exec chmod 755 {} +

echo "=== Building ${IPK_FILE} ==="
rm -rf build "$IPK_FILE"
mkdir -p build

printf "2.0\n" > build/debian-binary
tar --owner=0 --group=0 -czf build/control.tar.gz -C CONTROL .
tar --owner=0 --group=0 -czf build/data.tar.gz -C data .

ar r "$IPK_FILE" build/debian-binary build/control.tar.gz build/data.tar.gz
rm -rf build

echo "SUCCESS: Built ${IPK_FILE}"