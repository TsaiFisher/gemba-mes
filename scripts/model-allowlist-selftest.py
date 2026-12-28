#!/usr/bin/env python3
"""安裝腳本模型允許清單檢查的自我測試（C7 D4、§9 #1）：不連 Ollama、不下載、不動工作樹。

驗三件事：
  ① 比對：scripts/model-allowlist-cases.txt 每一筆，`setup-qa-assistant.sh --classify` 的結果都相符。
     這份案例也是 C# 實作（ModelAllowlistTests）在跑的同一份——兩份實作不能各說各話。
  ② 守門行為：
     · 清單外、沒帶 --allow-unlisted → 結束碼 3，在連線之前就擋下
     · 清單外、帶 --allow-unlisted   → 印出「此模型不在允許清單，未經題庫驗證」並往下走
     · 禁止列、帶 --allow-unlisted   → 仍然結束碼 3
     · --check 模式同樣受檢查；清單檔讀不到時不放行
  ③ 突變驗證：把腳本改成「放行參數對禁止列也有效」、或「不去 tag」，①② 必須至少紅一項。
     自我測試抓不到這兩種突變，就等於沒有守門。

⚠️ 全部執行都指向一個剛確認沒有人在聽的本機埠：允許列會「通過檢查、連線失敗、結束碼 1」，
   永遠到不了下載那一步。2026-12-22 實作時曾因 `--classify ""` 被當成沒帶參數，
   對開發機的 Ollama 實際下載了 6.58 GB——這支測試絕不能重蹈。

用法：scripts/model-allowlist-selftest.py            # 測正式腳本＋突變驗證
      scripts/model-allowlist-selftest.py --no-mutate
"""

from __future__ import annotations

import os
import shutil
import socket
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCRIPT_REL = Path("scripts") / "setup-qa-assistant.sh"
LIST_REL = Path("deploy") / "model-allowlist.md"
CASES = ROOT / "scripts" / "model-allowlist-cases.txt"

UNLISTED_WARNING = "此模型不在允許清單，未經題庫驗證"


def closed_port() -> int:
    """取一個本機沒有人在聽的埠：先綁 0 取得系統配的埠再關掉。"""
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    with socket.socket() as s:
        s.settimeout(0.5)
        if s.connect_ex(("127.0.0.1", port)) == 0:
            raise SystemExit(f"埠 {port} 有人在聽，為免誤觸下載，中止")
    return port


DEAD_URL = f"http://127.0.0.1:{closed_port()}"


def run(tree: Path, *args: str) -> subprocess.CompletedProcess:
    env = {k: v for k, v in os.environ.items() if k not in ("OLLAMA_URL", "CHAT_MODEL", "EMBED_MODEL")}
    env["OLLAMA_URL"] = DEAD_URL
    return subprocess.run(["bash", str(tree / SCRIPT_REL), "--url", DEAD_URL, *args],
                          capture_output=True, text=True, env=env, timeout=60)


def load_cases() -> list[tuple[str, str]]:
    out = []
    for raw in CASES.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        *model, verdict = line.split()
        m = " ".join(model)
        out.append(("" if m == '""' else m, verdict))
    return out


def check(tree: Path) -> list[str]:
    """回傳失敗清單（空＝全綠）。"""
    fails: list[str] = []
    cases = load_cases()
    if len(cases) < 40:
        fails.append(f"案例只有 {len(cases)} 筆，檔案可能被截斷")

    # ① 比對
    for model, want in cases:
        r = run(tree, "--classify", model)
        got = r.stdout.strip()
        if r.returncode != 0 or got != want:
            fails.append(f"--classify {model!r}：預期 {want}，得到 {got!r}（rc={r.returncode}）{r.stderr.strip()}")

    # ② 守門行為
    def expect(label: str, args: tuple[str, ...], rc: int, must: str | None = None, must_not: str | None = None):
        r = run(tree, *args)
        out = r.stdout + r.stderr
        if r.returncode != rc:
            fails.append(f"{label}：預期結束碼 {rc}，得到 {r.returncode}\n{out.strip()}")
        if must and must not in out:
            fails.append(f"{label}：輸出應含「{must}」\n{out.strip()}")
        if must_not and must_not in out:
            fails.append(f"{label}：輸出不應含「{must_not}」\n{out.strip()}")

    expect("允許列（預設）通過檢查、止於連線", (), 1, must="連不上 Ollama")
    expect("允許列不同 tag 寫法", ("--chat", "GEMMA3:12b-it-q4_K_M", "--embed", "snowflake-arctic-embed2:568m"), 1,
           must="連不上 Ollama")
    expect("清單外沒帶放行參數", ("--chat", "llama3.1:8b"), 3, must="不在模型允許清單", must_not="連不上 Ollama")
    expect("清單外帶放行參數", ("--chat", "llama3.1:8b", "--allow-unlisted"), 1, must=UNLISTED_WARNING)
    expect("清單外的嵌入模型沒帶放行參數", ("--embed", "nomic-embed-text"), 3, must="不在模型允許清單")
    for fb in ("qwen2.5:14b", "qwen2.5:latest", "Qwen2.5:7b-instruct-q4_K_M", "hf.co/Qwen/Qwen2.5-7B-Instruct-GGUF"):
        expect(f"禁止列帶放行參數 {fb}", ("--chat", fb, "--allow-unlisted"), 3, must="一律不安裝",
               must_not="連不上 Ollama")
    expect("禁止列嵌入模型帶放行參數", ("--embed", "bge-m3", "--allow-unlisted"), 3, must="一律不安裝")
    expect("--check 模式也受檢查", ("--check", "--chat", "deepseek-r1:8b"), 3, must="一律不安裝")
    expect("--classify 空字串只比對不往下跑", ("--classify", ""), 0, must="Unlisted", must_not="Ollama")

    # 清單檔讀不到 → 不放行
    with tempfile.TemporaryDirectory() as t:
        bare = Path(t)
        (bare / "scripts").mkdir()
        shutil.copy2(tree / SCRIPT_REL, bare / SCRIPT_REL)
        r = run(bare)
        if r.returncode != 3 or "讀不到模型允許清單" not in r.stderr:
            fails.append(f"清單檔不存在時應結束碼 3 並說明，得到 rc={r.returncode}\n{(r.stdout + r.stderr).strip()}")
    return fails


def mutated_tree(tmp: Path, old: str, new: str) -> Path:
    (tmp / "scripts").mkdir(parents=True)
    (tmp / "deploy").mkdir()
    shutil.copy2(ROOT / LIST_REL, tmp / LIST_REL)
    text = (ROOT / SCRIPT_REL).read_text(encoding="utf-8")
    if text.count(old) != 1:
        raise SystemExit(f"突變錨點不唯一或已不存在，自我測試需要跟著更新：{old!r}")
    (tmp / SCRIPT_REL).write_text(text.replace(old, new), encoding="utf-8")
    return tmp


MUTATIONS = [
    ("放行參數也放行禁止列",
     '        Forbidden)\n            echo "❌ $model 屬於禁止使用的模型',
     '        Forbidden)\n            [ "$ALLOW_UNLISTED" -eq 1 ] && return 0\n            echo "❌ $model 屬於禁止使用的模型'),
    ("不去 tag",
     'name = name.split(":", 1)[0]',
     'name = name'),
]


def main() -> int:
    fails = check(ROOT)
    for f in fails:
        print("❌", f)
    print(f"{'✅' if not fails else '❌'} 正式腳本：{len(load_cases())} 筆比對案例＋守門行為，{len(fails)} 項不符")

    if "--no-mutate" not in sys.argv:
        for label, old, new in MUTATIONS:
            with tempfile.TemporaryDirectory() as t:
                caught = check(mutated_tree(Path(t), old, new))
            if caught:
                print(f"✅ 突變「{label}」被抓到（{len(caught)} 項紅）")
            else:
                print(f"❌ 突變「{label}」沒有被抓到——自我測試失效")
                fails.append(label)
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
