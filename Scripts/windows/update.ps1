# BYOD 考試程式更新：從 GitHub Release（windows-latest）下載最新版，覆蓋本資料夾。
# 由「更新.cmd」執行。只動本資料夾與暫存檔（結束時刪除），不改系統設定、不需系統管理員權限。
# 保留：exams\（各場考試資料）、logs\（日誌）。
param([switch]$Force)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # PowerShell 5.1 的進度列會讓下載慢很多
$Base = 'https://github.com/Fenghsuisme/BYOD/releases/download/windows-latest'
$Dir = $PSScriptRoot
$Temp = Join-Path $env:TEMP ('byod_update_' + [guid]::NewGuid().ToString('N'))

function Done($code) {
    if (Test-Path $Temp) { Remove-Item -Recurse -Force $Temp -ErrorAction SilentlyContinue }
    Write-Host ''
    Read-Host '按 Enter 關閉' | Out-Null
    exit $code
}

function Download($url, $out) {
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path $curl) {
        # Windows 10 1803 以後內建 curl：有進度列、速度快
        & $curl -fL --retry 3 --connect-timeout 20 -o $out $url
        if ($LASTEXITCODE -ne 0) { throw "下載失敗（curl 結束代碼 $LASTEXITCODE）：$url" }
    } else {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $out
    }
}

try {
    Write-Host '=== BYOD 考試程式更新 ===' -ForegroundColor Cyan
    Write-Host "程式資料夾：$Dir"

    if (-not (Test-Path (Join-Path $Dir 'ByodKioskBrowser.exe'))) {
        Write-Host '找不到 ByodKioskBrowser.exe：請把「更新.cmd」放在考試程式資料夾裡執行。' -ForegroundColor Red
        Done 1
    }

    # 考試程式（或它啟動的 MySQL / 編譯器）還在執行時無法覆蓋
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($Dir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) } catch { $false } })
    if ($running.Count -gt 0) {
        Write-Host ('考試程式仍在執行（' + (($running | ForEach-Object { $_.ProcessName }) -join ', ') + '），請先結束再更新。') -ForegroundColor Red
        Done 1
    }

    New-Item -ItemType Directory -Path $Temp | Out-Null

    # 先比對版本（小檔案），已是最新就不必下載整包
    $localFile = Join-Path $Dir 'BUILD_COMMIT'
    $local = if (Test-Path $localFile) { (Get-Content $localFile -Raw).Trim() } else { '' }
    $remoteFile = Join-Path $Temp 'BUILD_COMMIT'
    Write-Host '檢查最新版本…'
    Download "$Base/BUILD_COMMIT" $remoteFile
    $remote = (Get-Content $remoteFile -Raw).Trim()
    $short = { param($s) if ($s.Length -ge 7) { $s.Substring(0, 7) } elseif ($s) { $s } else { '未知' } }
    Write-Host ('目前版本：' + (& $short $local) + '　最新版本：' + (& $short $remote))
    if ($local -and $local -eq $remote -and -not $Force) {
        Write-Host '已經是最新版，不需要更新。' -ForegroundColor Green
        Done 0
    }

    Write-Host '下載最新版（約數百 MB，請稍候）…'
    $zip = Join-Path $Temp 'byod-windows-x64.zip'
    Download "$Base/byod-windows-x64.zip" $zip

    Write-Host '解壓縮…'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $extract = Join-Path $Temp 'x'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $extract)
    $src = Join-Path $extract 'BYOD-Exam'
    if (-not (Test-Path (Join-Path $src 'ByodKioskBrowser.exe'))) { throw '下載的檔案內容不正確（找不到 ByodKioskBrowser.exe）' }

    # 下載的版本以壓縮檔內的為準（避免版本檔與壓縮檔在上傳途中不一致）
    $newFile = Join-Path $src 'BUILD_COMMIT'
    if (Test-Path $newFile) { $remote = (Get-Content $newFile -Raw).Trim() }

    Write-Host '更新檔案…'
    # /MIR：讓程式檔與新版完全一致（刪掉舊版多出來的檔案）；/XD 保留考試資料與日誌
    & robocopy $src $Dir /MIR /XD (Join-Path $Dir 'exams') (Join-Path $Dir 'logs') /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "複製檔案失敗（robocopy 結束代碼 $LASTEXITCODE）" }

    Write-Host ('更新完成：版本 ' + (& $short $remote)) -ForegroundColor Green
    Done 0
}
catch {
    Write-Host ('更新失敗：' + $_.Exception.Message) -ForegroundColor Red
    Write-Host '原本的程式沒有被改動（或只更新了部分檔案，可再執行一次「更新.cmd」）。'
    Done 1
}
