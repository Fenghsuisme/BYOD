#!/usr/bin/env bash
#
# 下載資料庫模式所需的前端函式庫，佈署到 App/Assets/webapp/dbtools（本地載入，不外連）：
#   - mammoth.js：把題目 .docx 轉成可編輯的 HTML
#   - sql.js    ：SQLite 編譯成 WebAssembly，資料庫只存在記憶體（不寫入硬碟、零殘留）
# 用法： ./Scripts/fetch-dbtools.sh
#
set -euo pipefail

MAMMOTH_VERSION="1.8.0"
SQLJS_VERSION="1.10.3"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(dirname "$SCRIPT_DIR")"
TARGET="$PROJECT_ROOT/App/Assets/webapp/dbtools"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

fetch() {
    local url="$1" out="$2"
    echo "  $url"
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --connect-timeout 20 --retry 3 --retry-delay 3 "$url" -o "$out"
    elif command -v wget >/dev/null 2>&1; then
        wget -q -T 20 -t 3 -O "$out" "$url"
    else
        echo "找不到 curl 或 wget，無法下載。" >&2
        exit 1
    fi
}

echo "下載 mammoth $MAMMOTH_VERSION / sql.js $SQLJS_VERSION ..."
fetch "https://registry.npmjs.org/mammoth/-/mammoth-$MAMMOTH_VERSION.tgz" "$TMP/mammoth.tgz"
fetch "https://registry.npmjs.org/sql.js/-/sql.js-$SQLJS_VERSION.tgz" "$TMP/sqljs.tgz"

mkdir -p "$TMP/mammoth" "$TMP/sqljs"
tar -xzf "$TMP/mammoth.tgz" -C "$TMP/mammoth"
tar -xzf "$TMP/sqljs.tgz" -C "$TMP/sqljs"

for f in "$TMP/mammoth/package/mammoth.browser.min.js" \
         "$TMP/sqljs/package/dist/sql-wasm.js" \
         "$TMP/sqljs/package/dist/sql-wasm.wasm"; do
    if [[ ! -f "$f" ]]; then
        echo "找不到 $(basename "$f")，套件結構可能已變更。" >&2
        exit 1
    fi
done

mkdir -p "$TARGET"
cp "$TMP/mammoth/package/mammoth.browser.min.js" \
   "$TMP/sqljs/package/dist/sql-wasm.js" \
   "$TMP/sqljs/package/dist/sql-wasm.wasm" "$TARGET/"

echo "完成。已就位：$TARGET"
