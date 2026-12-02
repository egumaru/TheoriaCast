"""Exercise the open composition form and the registered Codex MCP client together."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys


class CodexClient:
    def __init__(self, atelier_url=None):
        self.server = "theoria-music" if atelier_url is None else "theoria-music-check"
        cmd = [shutil.which("codex")]
        if atelier_url is not None:
            cmd += ["-c", f"mcp_servers.{self.server}.url=" + json.dumps(atelier_url.rstrip("/") + "/mcp")]
        self.process = subprocess.Popen([*cmd, "app-server"], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, encoding="utf-8")
        self.sequence = 0
        self.call("initialize", {"clientInfo":{"name":"studio_check","version":"1"},
                                  "capabilities":{"experimentalApi":True}})
        self.process.stdin.write('{"method":"initialized"}\n')
        self.process.stdin.flush()
        self.thread = self.call("thread/start", {"cwd":str(Path.cwd()), "ephemeral":True,
                                "approvalPolicy":"never", "sandbox":"read-only"})["thread"]["id"]

    def call(self, method, params):
        self.sequence += 1
        self.process.stdin.write(json.dumps({"id":self.sequence,"method":method,"params":params}) + "\n")
        self.process.stdin.flush()
        for line in self.process.stdout:
            reply = json.loads(line)
            if reply.get("id") == self.sequence:
                if "error" in reply:
                    raise ValueError(reply["error"])
                return reply["result"]
        raise RuntimeError("Codex disconnected")

    def tool(self, name, **args):
        reply = self.call("mcpServer/tool/call", {"threadId":self.thread, "server":self.server,
                          "tool":name, "arguments":args})
        if reply.get("isError"):
            raise RuntimeError(reply["content"])
        return json.loads(reply["content"][0]["text"])

    def close(self):
        self.process.terminate()
        self.process.wait(timeout=15)


def check_vocal_retune(page, codex):
    from playwright.sync_api import expect
    jobs_before = [job["id"] for job in codex.tool("list_jobs")]
    score = "M:4/4\nL:1/4\nQ:1/4=120\nK:C\n% verse\nV: Vocal\nCDEF|\nV: Ins\nZ|\n"
    original = "[Verse]\nあさ\nゆめ"
    suggestion = {"lyrics":"[Verse]\n朝\n夢", "readings":{"朝":"あさ","夢":"ゆめ"}, "score_abc":score.replace("CDEF","DEFG")}
    page.locator("[data-page=compose]").click()
    form = page.locator("#composeForm")
    form.locator("input[value=generate_vocal]").check()
    if not page.locator("#materials").evaluate("e => e.open"):
        page.locator("#materials summary").click()
    form.locator("[name=score_abc]").fill(score)
    form.locator("[name=reading_rules]").fill("朝 → あさ")
    form.locator("[name=lyrics]").fill(original)
    form.locator("[name=prompt_md]").fill("")
    page.locator("#checkVocalScore").click()
    with page.expect_response(lambda r:r.url.endswith("/studio/requests") and r.request.method=="POST") as reply:
        page.get_by_text("この診断で歌詞を相談",exact=True).click()
    request = reply.value.json()
    brief = codex.tool("retune_vocal_recipe",consultation_id=request["id"])
    assert brief["draft"]["lyrics"] == original and brief["draft"]["readings"] == {"朝":"あさ"}
    assert brief["input_sha256"] == request["diagnosis"]["meta"]["input_sha256"]
    assert brief["sections"][0]["phrases"][0]["subphrase_attacks"] == [4]
    assert codex.tool("retune_vocal_recipe",consultation_id=request["id"]) == brief
    codex.tool("suggest_in_studio",id=request["id"],reply="読みと旋律の変更案です。",changes=suggestion)
    preview = page.locator("#studioPreview")
    expect(preview.locator("pre").filter(has_text=suggestion["lyrics"])).to_be_visible()
    preview.get_by_text("提案後の音数・モーラ密度",exact=True).click()
    expect(preview.locator(".vocal-measurements")).to_contain_text("密度 1（未較正）")
    expect(form.locator("[name=score_abc]")).to_have_value(score)
    form.locator("[name=lyrics]").fill("手元で変更")
    apply = preview.get_by_text("この提案を下書きに使う",exact=True)
    apply.click()
    expect(page.locator("#studioStatus")).to_contain_text("相談の後で編集")
    assert codex.tool("get_studio_request",id=request["id"])["status"] == "suggested"
    form.locator("[name=lyrics]").fill(original)
    preview.locator("input[value=score_abc]").uncheck()
    apply.click()
    expect(form.locator("[name=score_abc]")).to_have_value(score)
    expect(form.locator("[name=lyrics]")).to_have_value(suggestion["lyrics"])
    expect(form.locator("[name=reading_rules]")).to_have_value("朝 → あさ\n夢 → ゆめ")
    decision = codex.tool("get_studio_request",id=request["id"])
    assert decision["status"] == "applied" and decision["applied_fields"] == ["lyrics","readings"]
    assert [job["id"] for job in codex.tool("list_jobs")] == jobs_before
    print("PASS: retained brief, MCP suggestion, multiline diff, recalculation, conflict and explicit adoption",flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("url")
    parser.add_argument("--playwright-path")
    args = parser.parse_args()
    if args.playwright_path:
        sys.path.insert(0, args.playwright_path)
    from playwright.sync_api import expect, sync_playwright
    codex = CodexClient(args.url)
    try:
        with sync_playwright() as p:
            browser = p.chromium.launch(channel="msedge", headless=True)
            page = browser.new_page(locale="ja-JP",viewport={"width":412,"height":860})
            errors = []
            page.on("pageerror", lambda e: errors.append(str(e)))
            page.goto(args.url)
            page.get_by_label("テーマ",exact=True).fill("雨上がりの散歩")
            page.get_by_label("長さ（秒）",exact=True).fill("12")
            page.get_by_text("Codex と一緒に考える",exact=True).click()
            page.get_by_label("相談したいこと").fill("曲の最後に雨粒がひとつ落ちるような、楽器とテンポを考えてください。")

            def ask():
                with page.expect_response(lambda r:r.url.endswith("/studio/requests") and r.request.method=="POST") as response:
                    page.get_by_text("今の下書きで相談する",exact=True).click()
                return response.value.json()["id"]

            first = ask()
            assert first in [r["id"] for r in codex.tool("list_studio_requests")]
            assert codex.tool("get_studio_request",id=first)["draft"]["theme"] == "雨上がりの散歩"
            codex.tool("suggest_in_studio",id=first,reply="最後の一音を響かせましょう。",changes={"theme":"雨粒の余韻"})
            page.get_by_label("テーマ",exact=True).fill("窓辺の雨粒")
            page.get_by_text("この提案を下書きに使う",exact=True).click()
            assert "相談の後で編集" in page.locator("#studioStatus").inner_text()
            assert page.get_by_label("テーマ",exact=True).input_value() == "窓辺の雨粒"
            second = ask()
            assert codex.tool("get_studio_request",id=first)["status"] == "closed"
            other = browser.new_page(locale="ja-JP")
            other.goto(args.url)
            assert other.get_by_label("テーマ",exact=True).input_value() == ""
            page.reload()
            suggestion = {"style":"delicate piano waltz", "instruments":"ピアノの三拍子、最後に鉄琴を一音", "bpm":84}
            codex.tool("suggest_in_studio",id=second,reply="ピアノの三拍子が止まったところに、鉄琴を一音だけ残す案です。",changes=suggestion)
            page.get_by_text("この提案を下書きに使う",exact=True).click()
            expect(page.locator("[name=instruments]")).to_have_value(suggestion["instruments"])
            assert codex.tool("get_studio_request",id=second)["status"] == "applied"
            assert other.locator("[name=instruments]").input_value() == ""
            with page.expect_response(lambda r:r.url.endswith("/jobs") and r.request.method=="POST") as response:
                page.get_by_text("作曲を予約",exact=True).click()
            job = response.value.json()
            assert response.value.status == 202 and job["spec"]["bpm"] == 84 and job["spec"]["style"] == suggestion["style"]
            assert not errors, errors
            print(json.dumps({"consultation":second,"job":job["id"],"overlap_protected":True,"tab_isolation":True,
                              "page_reload":True,"state":job["state"]}),flush=True)
            check_vocal_retune(page,codex)
            browser.close()
    finally:
        codex.close()


if __name__ == "__main__":
    main()
