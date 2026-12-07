#!/usr/bin/env bash
#
# 下載資料庫模式所需的前端函式庫，佈署到 App/Assets/webapp/dbtools（本地載入，不外連）：
#   - docx-preview（Apache-2.0）：照 Word 原樣顯示題目 .docx（字型、題號、表格、頁首頁尾）
#   - jszip（MIT）：docx-preview 解壓 .docx 用
# （MySQL 本體由 Scripts/fetch-mysql.sh 另外打包）
# 用法： ./Scripts/fetch-dbtools.sh
#
set -euo pipefail

DOCX_PREVIEW_VERSION="0.4.1"
JSZIP_VERSION="3.10.1"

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

echo "下載 docx-preview ${DOCX_PREVIEW_VERSION} / jszip ${JSZIP_VERSION} ..."
fetch "https://registry.npmjs.org/docx-preview/-/docx-preview-$DOCX_PREVIEW_VERSION.tgz" "$TMP/docx-preview.tgz"
fetch "https://registry.npmjs.org/jszip/-/jszip-$JSZIP_VERSION.tgz" "$TMP/jszip.tgz"

mkdir -p "$TMP/dp" "$TMP/jz"
tar -xzf "$TMP/docx-preview.tgz" -C "$TMP/dp"
tar -xzf "$TMP/jszip.tgz" -C "$TMP/jz"

for f in "$TMP/dp/package/dist/docx-preview.min.js" "$TMP/jz/package/dist/jszip.min.js"; do
    if [[ ! -f "$f" ]]; then
        echo "找不到 $(basename "$f")，套件結構可能已變更。" >&2
        exit 1
    fi
done

rm -rf "$TARGET"
mkdir -p "$TARGET"
cp "$TMP/dp/package/dist/docx-preview.min.js" "$TMP/jz/package/dist/jszip.min.js" "$TARGET/"

echo "完成。已就位：$TARGET"
