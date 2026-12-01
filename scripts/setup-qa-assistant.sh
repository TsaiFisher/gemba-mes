#!/usr/bin/env bash
# 手冊 Q&A 助理（Features:QaAssistant）的推論模型初始化。
#
# 做四件事：
#   1. 確認 Ollama 連得上（走 HTTP API，所以 Ollama 裝在別台、經通道轉進來也能用）
#   2. 拉生成模型與嵌入模型（--check 則只檢查、不下載）
#   3. 驗證：兩顆都在清單上、嵌入模型真的吐得出向量（印出維度）
#   4. 印出可直接貼上的組態
#
# 預設值即規格定案（.claude/specifications/llm-qa-and-report-tools.md）：
#   生成 gemma4:latest（定案 #44，Apache 2.0，Google）
#   嵌入 snowflake-arctic-embed2（定案 #41）
# 機器沒有獨顯、記憶體吃緊時可改用較小的生成模型，例如 --chat gemma3:4b。
# ⚠️ 模型來源有限制（規格 §四）：不得改用中國大陸來源的模型（例如 qwen、bge 系列）。
#
# ⚠️ 嵌入模型「同名不同版」：Ollama 的 tag（含 :latest）會隨上游更新而指向新版本。
#    已建好的檢索索引是用舊版向量算的，換版後**不會報錯，只會默默降低召回**。
#    所以本腳本在下載前後各記一次 digest，嵌入模型一旦被換掉就大聲提醒重建索引。
#
# 用法：
#   scripts/setup-qa-assistant.sh                     # 用預設模型，連 127.0.0.1:11434
#   scripts/setup-qa-assistant.sh --chat gemma3:4b    # 換生成模型
#   scripts/setup-qa-assistant.sh --url http://127.0.0.1:11435 --check
#   環境變數 OLLAMA_URL／CHAT_MODEL／EMBED_MODEL 亦可，命令列參數優先。
set -euo pipefail

OLLAMA_URL="${OLLAMA_URL:-http://127.0.0.1:11434}"
CHAT_MODEL="${CHAT_MODEL:-gemma4:latest}"
EMBED_MODEL="${EMBED_MODEL:-snowflake-arctic-embed2}"
CHECK_ONLY=0

usage() { sed -n '2,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; }

while [ $# -gt 0 ]; do
    case "$1" in
        --url)   OLLAMA_URL="${2:?--url 需要參數}"; shift 2 ;;
        --chat)  CHAT_MODEL="${2:?--chat 需要參數}"; shift 2 ;;
        --embed) EMBED_MODEL="${2:?--embed 需要參數}"; shift 2 ;;
        --check) CHECK_ONLY=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "未知參數：$1（--help 看用法）" >&2; exit 2 ;;
    esac
done
OLLAMA_URL="${OLLAMA_URL%/}"

command -v curl >/dev/null    || { echo "❌ 需要 curl" >&2; exit 1; }
command -v python3 >/dev/null || { echo "❌ 需要 python3（解析 JSON 用）" >&2; exit 1; }

# 從 /api/tags 取某顆模型的 digest；不存在印空字串。
# 名稱比對規則與 app 相同（OllamaClient.ModelMatches）：沒寫 tag 等同 :latest。
digest_of() {
    curl -sf -m 10 "$OLLAMA_URL/api/tags" | python3 -I -c '
import sys, json
want = sys.argv[1].lower()
alts = {want} if ":" in want else {want, want + ":latest"}
for m in json.load(sys.stdin).get("models", []):
    if (m.get("name") or "").lower() in alts:
        print(m.get("digest", "")); break
' "$1"
}

size_of() {
    curl -sf -m 10 "$OLLAMA_URL/api/tags" | python3 -I -c '
import sys, json
want = sys.argv[1].lower()
alts = {want} if ":" in want else {want, want + ":latest"}
for m in json.load(sys.stdin).get("models", []):
    if (m.get("name") or "").lower() in alts:
        print("%.2f GB" % (m.get("size", 0) / 1e9)); break
' "$1"
}

pull() {
    local model="$1"
    echo "⬇  下載 $model（第一次可能要數分鐘到數十分鐘，視網速而定）…"
    local body
    body="$(python3 -I -c 'import json,sys; print(json.dumps({"model": sys.argv[1], "stream": False}))' "$model")"
    local out
    # 不設 -m：大模型下載時間無上限；連線階段仍有 --connect-timeout。
    if ! out="$(curl -sS --connect-timeout 10 -X POST "$OLLAMA_URL/api/pull" \
                 -H 'Content-Type: application/json' -d "$body" 2>&1)"; then
        echo "❌ 下載 $model 失敗：$out" >&2; return 1
    fi
    if [[ "$out" == *'"error"'* ]]; then
        echo "❌ 下載 $model 失敗：$out" >&2; return 1
    fi
}

# ── 1. 連線 ──────────────────────────────────────────────────────────────
if ! ver="$(curl -sf -m 5 "$OLLAMA_URL/api/version")"; then
    cat >&2 <<EOF
❌ 連不上 Ollama：$OLLAMA_URL
   · 還沒裝：到官方網站 https://ollama.com/download 安裝（只用官方來源）
   · 裝了沒啟動：Linux 執行 \`ollama serve\`；Windows 從開始選單啟動 Ollama
   · 裝在別台／經通道：用 --url 指定位址
   ⚠️ Ollama 預設無認證，只綁 127.0.0.1，不可設成 0.0.0.0。
EOF
    exit 1
fi
echo "✅ Ollama 連線正常：$OLLAMA_URL（$ver）"

# ── 2. 下載 ──────────────────────────────────────────────────────────────
embed_before="$(digest_of "$EMBED_MODEL")"
if [ "$CHECK_ONLY" -eq 0 ]; then
    pull "$CHAT_MODEL"
    pull "$EMBED_MODEL"
fi

# ── 3. 驗證 ──────────────────────────────────────────────────────────────
fail=0
for m in "$CHAT_MODEL" "$EMBED_MODEL"; do
    d="$(digest_of "$m")"
    if [ -n "$d" ]; then
        echo "✅ $m  digest ${d:0:12}  $(size_of "$m")"
    else
        hint=""; [ "$CHECK_ONLY" -eq 1 ] && hint="（--check 模式不下載，拿掉 --check 再跑一次）"
        echo "❌ $m 不在 Ollama 的模型清單上$hint" >&2
        fail=1
    fi
done
[ "$fail" -eq 0 ] || exit 1

embed_after="$(digest_of "$EMBED_MODEL")"
if [ -n "$embed_before" ] && [ "$embed_before" != "$embed_after" ]; then
    cat <<EOF

🚨 嵌入模型 $EMBED_MODEL 已被換成新版本（${embed_before:0:12} → ${embed_after:0:12}）。
   既有的檢索索引是用舊版向量算的，不重建的話不會報錯、只會默默降低召回。
   請重建 Q&A 索引（手冊／擷取物）後再上線。
EOF
fi

dim="$(curl -sf -m 120 -X POST "$OLLAMA_URL/api/embed" -H 'Content-Type: application/json' \
        -d "$(python3 -I -c 'import json,sys; print(json.dumps({"model": sys.argv[1], "input": "測試"}))' "$EMBED_MODEL")" \
      | python3 -I -c 'import sys,json; e=json.load(sys.stdin).get("embeddings") or [[]]; print(len(e[0]))' 2>/dev/null || echo 0)"
if [ "${dim:-0}" -gt 0 ]; then
    echo "✅ 嵌入測試通過（向量維度 $dim）"
else
    echo "❌ $EMBED_MODEL 回不出向量——它可能不是嵌入模型（例如誤填成生成模型）" >&2
    exit 1
fi

# ── 4. 組態 ──────────────────────────────────────────────────────────────
cat <<EOF

設定方式擇一：

▸ appsettings.Development.json（或正式環境的 appsettings.Production.json）
  "Features": { "QaAssistant": {
      "Enabled": true,
      "OllamaUrl": "$OLLAMA_URL",
      "ChatModel": "$CHAT_MODEL",
      "EmbeddingModel": "$EMBED_MODEL" } }

▸ 環境變數（優先於 appsettings）
  export Features__QaAssistant__Enabled=true
  export Features__QaAssistant__OllamaUrl=$OLLAMA_URL
  export Features__QaAssistant__ChatModel=$CHAT_MODEL
  export Features__QaAssistant__EmbeddingModel=$EMBED_MODEL

改 EmbeddingModel 一定要重建索引（不同模型的向量不可比）。
EOF
