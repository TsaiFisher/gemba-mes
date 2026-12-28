#!/usr/bin/env bash
# 情境 2：開放測試 — Cloudflare Tunnel（quick tunnel）
#
# 原理：cloudflared 由 WSL 主動對外建立連線，取得一個 https://xxx.trycloudflare.com 網址。
#       TLS 由 Cloudflare 終結（憑證手機天生信任，不需安裝 CA），
#       並帶 X-Forwarded-Proto: https 回源 —— 已實測 app 的 UseForwardedHeaders 會正確改寫
#       scheme，Secure cookie 與 HttpsRedirection 均正常。
#       全程為出站連線，不需防火牆規則、不需管理員權限、app 留在 WSL（授權指紋不變）。
#
# ⚠️ 這個網址是「公開」的 —— 任何人取得即可存取 MES 登入頁，沒有額外保護。
#    測試結束請務必執行 ./open-test.sh stop。
#    app 以 Development 環境啟動（launchSettings），公開出去的是開發模式：
#    - 全新資料庫會自動建立 admin／Dev12345（首次登入強制改密碼）。在公開網址上，第一個用預設密碼
#      登入的人就能設定新密碼、取得管理員——所以開通道前會檢查 admin 是否仍待改密碼（步驟 1b）。
#    - 未處理的例外會顯示開發者錯誤頁（含 stack trace）。只開給測試手機，測完立刻 stop。
#
# 環境變數：MES_DB=<資料庫名稱>                 偵測不到 app 連的庫時才需要（步驟 1b；以 psql＋~/.pgpass 連線）
#           OPEN_TEST_SKIP_ADMIN_CHECK=1        已人工確認 admin 改過密碼、但本機查不到庫時才用
#
# 用法： ./open-test.sh          啟動並印出網址
#        ./open-test.sh url      重印目前網址
#        ./open-test.sh stop     停止 tunnel（app 保留）
#        ./open-test.sh stop-all 停止 tunnel 與 app
set -uo pipefail

PORT=5110
PROJ="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DIR="$HOME/.cache/mes-mobile-test"           # log 與網址檔刻意留在 ~/.cache，不污染專案目錄
APP_LOG="$DIR/app.log"
CF_LOG="$DIR/cf.log"
URL_FILE="$DIR/current-url.txt"
# cloudflared 依序尋找：環境變數 > PATH > ~/.local/bin
CLOUDFLARED="${CLOUDFLARED:-$(command -v cloudflared 2>/dev/null || echo "$HOME/.local/bin/cloudflared")}"
# 2026.7.3 的快速通道已失效（failed to parse quick Tunnel ID: invalid UUID length: 0），2026.12.0 起正常
CLOUDFLARED_MIN=2026.12.0
mkdir -p "$DIR"

case "${1:-start}" in
  stop)
    pkill -f "cloudflared tunnel --url http://localhost:$PORT" && echo "tunnel 已停止" || echo "沒有執行中的 tunnel"
    rm -f "$URL_FILE"
    exit 0 ;;
  stop-all)
    pkill -f "cloudflared tunnel --url http://localhost:$PORT" 2>/dev/null
    pkill -f "dotnet run --urls http://localhost:$PORT" 2>/dev/null
    rm -f "$URL_FILE"
    echo "tunnel 與 app 皆已停止"
    exit 0 ;;
  url)
    [ -f "$URL_FILE" ] && cat "$URL_FILE" || echo "目前沒有執行中的 tunnel"
    exit 0 ;;
esac

if [ ! -x "$CLOUDFLARED" ]; then
    cat >&2 <<EOF
⚠ 找不到 cloudflared（$CLOUDFLARED）。安裝方式（單一執行檔，免 root；版本 ≥ $CLOUDFLARED_MIN）：

  mkdir -p ~/.local/bin
  curl -fsSL https://github.com/cloudflare/cloudflared/releases/download/$CLOUDFLARED_MIN/cloudflared-linux-amd64 \\
       -o ~/.local/bin/cloudflared
  sha256sum ~/.local/bin/cloudflared   # 與 GitHub 該版 Release 頁列出的 SHA256 比對，一致才繼續
  chmod +x ~/.local/bin/cloudflared

或以環境變數指定既有路徑：CLOUDFLARED=/path/to/cloudflared $0
EOF
    exit 1
fi

CF_VER=$("$CLOUDFLARED" --version 2>/dev/null | grep -oE '[0-9]{4}\.[0-9]+\.[0-9]+' | head -1)
if [ -z "$CF_VER" ] || [ "$(printf '%s\n%s\n' "$CLOUDFLARED_MIN" "$CF_VER" | sort -V | head -1)" != "$CLOUDFLARED_MIN" ]; then
    echo "⚠ cloudflared 版本 ${CF_VER:-未知} 低於 $CLOUDFLARED_MIN：舊版快速通道會失敗（invalid UUID length: 0）。請依上方方式更新。" >&2
    exit 1
fi

echo "── 1. 啟動應用程式 ─────────────────────────────"
if curl -s -o /dev/null --max-time 2 "http://127.0.0.1:$PORT/"; then
    echo "   app 已在執行中，沿用既有進程"
else
    cd "$PROJ"
    setsid nohup dotnet run --urls "http://localhost:$PORT" > "$APP_LOG" 2>&1 < /dev/null &
    echo -n "   啟動中"
    until curl -s -o /dev/null --max-time 2 "http://127.0.0.1:$PORT/"; do echo -n "."; sleep 3; done
    echo " 就緒"
fi

echo
echo "── 1b. 公開前檢查：預設管理員帳號 ─────────────"
# 查的必須是 app「實際連的庫」：同一台常同時有 Core 與部署專案的庫（SmartFactoryMES／ProjectZ），
# 猜庫名查錯庫，就會在別的庫上放行。做法：先打 /health 讓 app 連一次資料庫（帶 X-Forwarded-Proto
# 免得被導向 https；與通道回源同一機制），再以 ss 找出監聽 $PORT 的行程連到 5432 的本機埠，
# 對 pg_stat_activity 查出這些連線所屬的庫。PostgreSQL 不在本機 5432 時偵測不到，改以 MES_DB 指定。
app_dbs() {
    local pid ports
    pid=$(ss -ltnpH "sport = :$PORT" 2>/dev/null | sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' | head -1)
    [ -n "$pid" ] || return 0
    curl -s -o /dev/null --max-time 10 -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$PORT/health" || true
    ports=$(ss -tnpH state established '( dport = :5432 )' 2>/dev/null | grep "pid=$pid," | awk '{print $3}' | sed 's/.*://' | paste -sd, -)
    [ -n "$ports" ] || return 0
    psql -d postgres -XAtq -c "SELECT DISTINCT datname FROM pg_stat_activity WHERE client_port IN ($ports) AND datname IS NOT NULL" 2>/dev/null
}
in_list() { local x; for x in $2; do [ "$x" = "$1" ] && return 0; done; return 1; }

if [ "${OPEN_TEST_SKIP_ADMIN_CHECK:-}" = "1" ]; then
    echo "   已略過（OPEN_TEST_SKIP_ADMIN_CHECK=1）"
else
    DBS=$(app_dbs)
    if [ -z "$DBS" ]; then
        DBS="${MES_DB:-}"
    elif [ -n "${MES_DB:-}" ] && ! in_list "$MES_DB" "$DBS"; then
        echo "   ✗ MES_DB=$MES_DB，但 app 實際連的是：$(echo $DBS)。不開公開通道。" >&2
        exit 1
    fi
    if [ -z "$DBS" ]; then
        cat >&2 <<EOF
   ✗ 偵測不到 app（:$PORT）連的資料庫，不開公開通道。
     以 MES_DB=<庫名> $0 指定 app 連的庫；本機沒有 psql／連不到庫、且已人工確認 admin 改過密碼時，
     才用 OPEN_TEST_SKIP_ADMIN_CHECK=1 $0。
EOF
        exit 1
    fi
    for DB in $DBS; do
        # MustChangePassword＝還沒改掉種子密碼 Dev12345（或管理員救援發的臨時密碼）
        pending=$(psql -d "$DB" -XAtq -c 'SELECT count(*) FROM "AspNetUsers" WHERE "NormalizedUserName" = $$ADMIN$$ AND "MustChangePassword"' 2>/dev/null)
        if [ $? -ne 0 ] || [ -z "$pending" ]; then
            echo "   ✗ 無法以 psql 查詢資料庫「$DB」，不開公開通道（略過方式見檔頭 OPEN_TEST_SKIP_ADMIN_CHECK）。" >&2
            exit 1
        elif [ "$pending" != "0" ]; then
            cat >&2 <<EOF
   ✗ 資料庫「$DB」的 admin 仍是預設／臨時密碼（MustChangePassword），不開公開通道。
     請先在本機 http://localhost:$PORT 以 admin 登入並改密碼，再重新執行 $0。
EOF
            exit 1
        fi
        echo "   ✓ admin 已改過密碼（$DB）"
    done
fi

echo
echo "── 2. 建立 Cloudflare Tunnel ───────────────────"
pkill -f "cloudflared tunnel --url http://localhost:$PORT" 2>/dev/null
: > "$CF_LOG"
# --protocol http2：預設 QUIC（UDP）在 WSL NAT 下會「no recent network activity」斷線，快速通道只有一條連線，一斷手機就是 Error 1033（2026-11-15 實測）
setsid nohup "$CLOUDFLARED" tunnel --url "http://localhost:$PORT" --protocol http2 > "$CF_LOG" 2>&1 < /dev/null &

echo -n "   等待網址"
for _ in $(seq 1 40); do
    if grep -qE "https://[a-z0-9-]+\.trycloudflare\.com" "$CF_LOG" 2>/dev/null; then break; fi
    echo -n "."; sleep 2
done
URL=$(grep -oE "https://[a-z0-9-]+\.trycloudflare\.com" "$CF_LOG" | head -1)
if [ -z "$URL" ]; then
    echo " 失敗，請查看 $CF_LOG"
    exit 1
fi
echo " 完成"
echo "$URL" > "$URL_FILE"

echo
echo "── 3. 端到端驗證 ───────────────────────────────"
for p in /mobile/index.html /mobile/sw.js /mobile/manifest.json; do
    printf "   %-24s HTTP %s\n" "$p" "$(curl -s -o /dev/null -w '%{http_code}' --max-time 15 "$URL$p")"
done

cat <<EOF

════════════════════════════════════════════════
 手機開啟： $URL/mobile/index.html
════════════════════════════════════════════════

 ⚠️ 此網址公開可存取，測試結束請執行： $0 stop
 ⚠️ 每次重啟 tunnel 網址都會變 —— 網址即 PWA 的 origin，
    換網址等於換一個新 origin，Service Worker 與離線快取會重來。
    若要連續多天測同一個 PWA，請維持這個 tunnel 不要重啟。

 目前網址： $0 url
 停止　　： $0 stop / $0 stop-all
EOF
