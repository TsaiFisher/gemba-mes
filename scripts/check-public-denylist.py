#!/usr/bin/env python3
"""公開發布的敏感詞閘門：要發布的那棵樹裡出現黑名單上的詞，就中止發布。

**它擋的是 gitleaks 擋不到的東西**：gitleaks 認得金鑰、權杖的格式，認不得「這是客戶名稱」
「這是內部網域」「這是某個廠的代號」。那些字串長得跟普通文字一樣，只有人知道它們敏感。

**黑名單不放在任何一個倉庫裡**（預設 ~/.config/gemba-publish/denylist.txt，可用環境變數
GEMBA_PUBLISH_DENYLIST 或 --denylist 指定）。黑名單本身就是一份敏感詞清單——放進私有倉庫，
它就跟著每一次 clone、每一個 worktree、每一份備份走；而一條過濾規則寫漏，它就跟著發布出去。

**檔案不存在＝中止，不是略過**。「沒有黑名單」與「黑名單是空的」要分開：前者可能只是換了
一台機器忘了帶，靜靜略過的話，那台機器發出去的版本就沒有這道檢查。沒有要擋的詞時，
建立一個空檔（或只有註解），表示有意識地確認過。

格式（一行一條，# 開頭與空行略過）：
    內部網域.example            ← 字面比對，不分大小寫
    re:\\bPLANT-[0-9]{3}\\b      ← re: 開頭＝正規表示式（Python 語法，不分大小寫）

用法：
    scripts/check-public-denylist.py <要發布的樹的目錄> [--denylist <檔案>]
命中時列出 檔案:行號 與黑名單第幾行（不印出黑名單的原文以外的上下文），exit 1。
"""
from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

DEFAULT = Path.home() / ".config" / "gemba-publish" / "denylist.txt"

# 二進位與大型產物不掃：比對的是文字，掃圖檔只會慢、不會更安全。
SKIP_SUFFIXES = {".png", ".jpg", ".jpeg", ".gif", ".ico", ".webp", ".woff", ".woff2", ".ttf", ".eot",
                 ".pdf", ".zip", ".gz", ".dll", ".exe", ".so", ".dylib", ".snk", ".mp4", ".webm"}
MAX_BYTES = 5 * 1024 * 1024


def load(path: Path) -> list[tuple[int, str, re.Pattern[str]]]:
    rules = []
    for no, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("re:"):
            try:
                rx = re.compile(line[3:], re.IGNORECASE)
            except re.error as e:
                sys.exit(f"❌ 黑名單第 {no} 行不是合法的正規表示式：{e}")
        else:
            rx = re.compile(re.escape(line), re.IGNORECASE)
        rules.append((no, line, rx))
    return rules


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("tree")
    ap.add_argument("--denylist", default=os.environ.get("GEMBA_PUBLISH_DENYLIST") or str(DEFAULT))
    args = ap.parse_args()

    deny = Path(args.denylist).expanduser()
    if not deny.is_file():
        print(f"❌ 找不到敏感詞黑名單：{deny}", file=sys.stderr)
        print("   沒有要擋的詞時請建立空檔，表示確認過：", file=sys.stderr)
        print(f"     mkdir -p {deny.parent} && touch {deny} && chmod 600 {deny}", file=sys.stderr)
        return 1

    rules = load(deny)
    root = Path(args.tree)
    hits = 0
    scanned = 0
    for path in sorted(p for p in root.rglob("*") if p.is_file()):
        if path.suffix.lower() in SKIP_SUFFIXES or ".git" in path.relative_to(root).parts:
            continue
        if path.stat().st_size > MAX_BYTES:
            continue
        try:
            text = path.read_text(encoding="utf-8")
        except (UnicodeDecodeError, OSError):
            continue
        scanned += 1
        rel = path.relative_to(root)
        # 路徑本身也要比：檔名或目錄名含客戶代號，內容乾淨也一樣洩漏。
        for no, _, rx in rules:
            if rx.search(str(rel)):
                print(f"  🚨 {rel}（路徑）：命中黑名單第 {no} 行")
                hits += 1
        for lineno, line in enumerate(text.splitlines(), 1):
            for no, _, rx in rules:
                if rx.search(line):
                    print(f"  🚨 {rel}:{lineno}：命中黑名單第 {no} 行")
                    hits += 1

    if hits:
        print(f"  ❌ 敏感詞命中 {hits} 處（黑名單 {deny}，{len(rules)} 條）。")
        return 1
    print(f"  ✅ 敏感詞黑名單通過（{len(rules)} 條 × {scanned} 個文字檔）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
