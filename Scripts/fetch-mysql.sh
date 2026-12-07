#!/usr/bin/env bash
#
# 下載 MySQL 8.0 免安裝版，只保留資料庫模式需要的檔案（mysqld + 執行期 DLL + share/），
# 放到 <目的地>/mysql/。CI 打包考試程式時使用；考試機不需要另外安裝 MySQL。
#
# 用法： ./Scripts/fetch-mysql.sh <win|linux> <目的地資料夾>
#   例：./Scripts/fetch-mysql.sh win publish   → publish/mysql/bin/mysqld.exe
#
# Windows 版的 mysqld.exe 另需 VC++ 2015-2022 執行期（MSVCP140 / VCRUNTIME140 / VCRUNTIME140_1），
# 由 CI 從 Windows runner 複製到 mysql/bin/（程式旁附帶，考試機不用安裝）。
#
set -euo pipefail

VERSION="8.0.44"
PLATFORM="${1:-}"
DEST="${2:-}"
if [[ -z "$PLATFORM" || -z "$DEST" ]]; then
    echo "用法：$0 <win|linux> <目的地資料夾>" >&2
    exit 1
fi

case "$PLATFORM" in
    win)
        FILE="mysql-$VERSION-winx64.zip"
        SHA256="4d9316d2955b0bd2b484e08bda67c18d7979e0622b84f2e9146d97f04ed9a2fc"
        ;;
    linux)
        FILE="mysql-$VERSION-linux-glibc2.17-x86_64-minimal.tar.xz"
        SHA256="ef1197e8edbdd916a6e5f1dc4525c5a2a29d5cd7c86f19cd17383ecf354ef67c"
        ;;
    *)
        echo "不支援的平台：${PLATFORM}（win / linux）" >&2
        exit 1
        ;;
esac

URL="https://cdn.mysql.com/Downloads/MySQL-8.0/$FILE"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "下載 MySQL ${VERSION}（${PLATFORM}）..."
echo "  $URL"
curl -fsSL --connect-timeout 20 --retry 3 --retry-delay 5 "$URL" -o "$TMP/$FILE"

if command -v sha256sum >/dev/null 2>&1; then
    ACTUAL="$(sha256sum "$TMP/$FILE" | cut -d' ' -f1)"
else
    ACTUAL="$(shasum -a 256 "$TMP/$FILE" | cut -d' ' -f1)"
fi
if [[ "$ACTUAL" != "$SHA256" ]]; then
    echo "SHA-256 不符：預期 $SHA256，實際 $ACTUAL" >&2
    exit 1
fi

echo "解壓中 ..."
mkdir -p "$TMP/x"
if [[ "$PLATFORM" == win ]]; then
    if command -v unzip >/dev/null 2>&1; then
        unzip -q "$TMP/$FILE" -d "$TMP/x"
    else
        7z x -y "-o$TMP/x" "$TMP/$FILE" > /dev/null
    fi
else
    tar -xJf "$TMP/$FILE" -C "$TMP/x"
fi
SRC="$(find "$TMP/x" -mindepth 1 -maxdepth 1 -type d | head -n1)"

OUT="$DEST/mysql"
rm -rf "$OUT"
mkdir -p "$OUT/bin"

if [[ "$PLATFORM" == win ]]; then
    cp "$SRC/bin/mysqld.exe" "$OUT/bin/"
    # 執行期 DLL（不含 *-debug.dll）；mysqld 會在執行中動態載入其中一部分
    find "$SRC/bin" -maxdepth 1 -name '*.dll' ! -name '*-debug.dll' -exec cp {} "$OUT/bin/" \;
    test -f "$OUT/bin/mysqld.exe"
else
    cp "$SRC/bin/mysqld" "$OUT/bin/"
    chmod +x "$OUT/bin/mysqld"
    if [[ -d "$SRC/lib/private" ]]; then
        mkdir -p "$OUT/lib"
        cp -R "$SRC/lib/private" "$OUT/lib/"
    fi
fi

# 錯誤訊息與字元集（只留英文訊息，其他語系用不到）
mkdir -p "$OUT/share"
cp -R "$SRC/share/english" "$SRC/share/charsets" "$OUT/share/"
find "$SRC/share" -maxdepth 1 -type f -exec cp {} "$OUT/share/" \;
cp "$SRC/LICENSE" "$OUT/" 2>/dev/null || true

echo "完成：${OUT}（$(du -sh "$OUT" | cut -f1)）"
