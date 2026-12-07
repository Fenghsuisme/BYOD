#!/usr/bin/env bash
#
# 在本機安裝桌面捷徑（每台機器跑一次即可）：
#   - 程式設計          → judge 網站
#   - OOP & DS          → 題目 PDF（BYOD_MODE=pdf）
#   - 資料庫            → Word 題目 + SQL 執行區（BYOD_MODE=db）
#   - 交作業（Moodle）  → Chrome 開 Moodle（已安裝 Chrome 時）
# 依「這個專案資料夾的實際位置」產生，並設定執行權限與信任，
# 同時放到桌面與應用程式清單（Activities 可搜尋）。
#
# 用法： ./Scripts/install-shortcut.sh
#
set -euo pipefail

SELF="$(readlink -f "${BASH_SOURCE[0]}")"
PROJECT_ROOT="$(dirname "$(dirname "$SELF")")"

if [[ ! -f "$PROJECT_ROOT/run.sh" ]]; then
    echo "找不到 $PROJECT_ROOT/run.sh，請確認腳本在專案的 Scripts/ 目錄下。" >&2
    exit 1
fi

# write_shortcut <檔案路徑> <顯示名稱> <啟動指令>
write_shortcut() {
    local target="$1" name="$2" exec_cmd="$3"
    mkdir -p "$(dirname "$target")"
    cat > "$target" <<EOF
[Desktop Entry]
Type=Application
Name=$name
Comment=競賽防弊瀏覽器（Kiosk）
Exec=bash -lc "cd '$PROJECT_ROOT' && $exec_cmd"
Path=$PROJECT_ROOT
Terminal=true
Icon=$PROJECT_ROOT/App/Assets/exam-icon.svg
Categories=Education;
EOF
    chmod +x "$target"
    gio set "$target" metadata::trusted true 2>/dev/null || true
}

DESKTOP_DIR="$(xdg-user-dir DESKTOP 2>/dev/null || true)"
[[ -z "${DESKTOP_DIR:-}" ]] && DESKTOP_DIR="$HOME/Desktop"
APPS_DIR="$HOME/.local/share/applications"
mkdir -p "$DESKTOP_DIR" "$APPS_DIR"

# 兩個入口
install_pair() {
    local file="$1" name="$2" cmd="$3"
    write_shortcut "$DESKTOP_DIR/$file" "$name" "$cmd"
    write_shortcut "$APPS_DIR/$file" "$name" "$cmd"
}

install_pair "EXAM-程式設計.desktop"      "程式設計"        "./run.sh"
install_pair "EXAM-OOP資料結構.desktop"   "OOP & DS"        "BYOD_MODE=pdf ./run.sh"
install_pair "EXAM-資料庫.desktop"        "資料庫"          "BYOD_MODE=db ./run.sh"

# 交作業：Chrome 開 Moodle（政策已鎖定只能開 Moodle，見 setup-chrome.sh）。
# --password-store=basic：不使用 GNOME 鑰匙圈，避免第一次開啟跳出「設定鑰匙圈密碼」視窗
if command -v google-chrome >/dev/null 2>&1; then
    MOODLE_URL="https://${BYOD_MOODLE_HOST:-elearningv4.nuk.edu.tw}/"
    for target in "$DESKTOP_DIR/EXAM-交作業.desktop" "$APPS_DIR/EXAM-交作業.desktop"; do
        cat > "$target" <<EOF
[Desktop Entry]
Type=Application
Name=交作業（Moodle）
Comment=上傳考試檔案到 Moodle
Exec=google-chrome --password-store=basic --no-first-run --no-default-browser-check $MOODLE_URL
Terminal=false
Icon=google-chrome
Categories=Education;
EOF
        chmod +x "$target"
        gio set "$target" metadata::trusted true 2>/dev/null || true
    done
fi

update-desktop-database "$APPS_DIR" 2>/dev/null || true

echo "完成。已在桌面建立圖示："
echo "  - 程式設計       （judge 網站）"
echo "  - OOP & DS       （題目 PDF）"
echo "  - 資料庫         （Word 題目 + SQL 執行區）"
echo "  - 交作業（Moodle）（已安裝 Chrome 時）"
echo ""
echo "若圖示顯示未信任，右鍵 → 允許執行；或按 Super 搜尋名稱開啟。"
echo "PDF 模式需在專案根目錄的 pdf-id.txt 填入 Google Drive 檔案 ID。"
echo "資料庫模式需在 db-id.txt 填入 Google Drive 資料夾連結（內含 .docx 與 .sql）。"
