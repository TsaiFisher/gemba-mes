#!/usr/bin/env bash
# 建立 app 專用的資料庫角色 mes_app，並把資料庫交給它擁有。
#
# 何時執行：
#   - 全新安裝：postgres 映像在 pgdata volume 為空、第一次初始化時，自動執行 /docker-entrypoint-initdb.d/ 下的腳本。
#     之後重啟、重建容器都不會再執行。
#   - 既有部署轉換：手動執行一次（步驟見 CONSULTANT-ONBOARDING.md〈既有部署改用 app 專用資料庫角色〉）。
#     可重複執行：角色已存在時改為更新密碼與屬性。
#
# 為什麼：app 原本以 POSTGRES_USER（超級使用者）連線。萬一出現 SQL 注入，超級使用者可以讀寫資料庫主機上的檔案、
# 執行作業系統指令（COPY … PROGRAM）、改伺服器設定、看到其他資料庫。mes_app 不是超級使用者、不能建庫、不能建角色，
# 但它是資料庫擁有者，所以啟動時的 EF Migration（建 schema、建表、改欄位）照常可跑。
# POSTGRES_USER 仍是超級使用者，只給初始化、備份、還原使用，不再給 app。
#
# 密碼：來自 db 服務的環境變數 MES_APP_PASSWORD（docker-compose.yml 由 .env 的 DB_APP_PASSWORD 帶入）。
# 以 psql \getenv 讀取，不出現在命令列參數。
#
# 本檔可能被執行（有執行權限）也可能被 source（沒有執行權限，例如在 Windows 取得的檔案）：
# 主體放在子 shell 裡，set 選項與 exit 都不會影響 postgres 映像的 entrypoint；失敗時子 shell 回傳非零，初始化中止。
(
  set -euo pipefail
  : "${POSTGRES_USER:?}" "${POSTGRES_DB:?}"
  if [ -z "${MES_APP_PASSWORD:-}" ]; then
    echo "[mes_app] 缺少 DB_APP_PASSWORD：請在 .env 設定 app 專用資料庫角色的密碼（至少 16 字元，不可與 DB_PASSWORD 相同）" >&2
    exit 1
  fi
  if [ "${#MES_APP_PASSWORD}" -lt 16 ]; then
    echo "[mes_app] DB_APP_PASSWORD 至少要 16 個字元" >&2
    exit 1
  fi
  if [ "$MES_APP_PASSWORD" = "${POSTGRES_PASSWORD:-}" ]; then
    echo "[mes_app] DB_APP_PASSWORD 不可與 DB_PASSWORD 相同（兩個角色的權限不同，密碼也要分開）" >&2
    exit 1
  fi

  psql -X -q -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
\getenv app_password MES_APP_PASSWORD
\getenv db_name POSTGRES_DB
SELECT NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'mes_app') AS need_create \gset
\if :need_create
CREATE ROLE mes_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'app_password';
\else
ALTER ROLE mes_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'app_password';
\endif
ALTER DATABASE :"db_name" OWNER TO mes_app;
SQL
  echo "[mes_app] 已建立／更新角色 mes_app（非超級使用者），資料庫 $POSTGRES_DB 的擁有者已設為 mes_app"
)
