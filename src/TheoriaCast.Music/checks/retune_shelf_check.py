"""Run the shelf-to-consultation workflow in Edge against a new, disposable shelf."""
import argparse
from contextlib import ExitStack
from pathlib import Path
import socket
import sys
import tempfile

from provider_check import read_json, service, wait_for
from studio_check import CodexClient
from vocal_diagnosis_api_check import fixture, seed


def verify(page, client, track_id, score):
    from playwright.sync_api import expect
    jobs = client.tool("list_jobs")
    page.locator("[data-page=library]").click()
    card = page.locator(f'article[data-vocal-track="{track_id}"]')
    card.get_by_text("歌詞・作った条件", exact=True).click()
    card.get_by_text("この楽譜で歌い直す", exact=True).click()
    form = page.locator("#composeForm")
    expect(form.locator("[name=score_abc]")).to_have_value(score)
    def open_consultation():
        page.locator("#checkVocalScore").click()
        with page.expect_response(lambda r:r.url.endswith("/studio/requests") and r.request.method=="POST") as response:
            page.get_by_text("この診断で歌詞を相談",exact=True).click()
        record = response.value.json()
        assert record["diagnosis"]["meta"]["track_id"] == track_id
        return record

    preview = page.locator("#studioPreview")
    original = form.locator("[name=lyrics]").input_value()
    for proposal in ({}, {"changes": {}}, {"changes": {"lyrics": original}}):
        record = open_consultation()
        client.tool("suggest_in_studio", id=record["id"], reply="現在の歌詞で歌えます。", **proposal)
        confirm = preview.get_by_role("button", name="確認した", exact=True)
        expect(confirm).to_be_enabled()
        with page.expect_response(lambda r:r.url.endswith(f"/{record['id']}/decision")) as response:
            confirm.click()
        assert response.value.ok
        saved = client.tool("get_studio_request", id=record["id"])
        assert saved["status"] == "applied" and saved.get("applied_fields") is None
        expect(form.locator("[name=lyrics]")).to_have_value(original)
        expect(form.locator("[name=score_abc]")).to_have_value(score)

    request = open_consultation()
    proposed = {"lyrics":"[Verse]\nあさゆめみるよる", "score_abc":score.replace("L:1/4","L:1/8").replace("CDEF","CDEFGABc")}
    client.tool("suggest_in_studio", id=request["id"], reply="歌詞と旋律を確認", changes=proposed)
    preview.get_by_text("提案後の音数・モーラ密度",exact=True).click()
    measures = preview.locator(".vocal-measurements")
    expect(measures).to_contain_text("密度 1（未較正）")
    preview.locator("[value=score_abc]").uncheck()
    expect(measures).to_contain_text("密度 2（未較正）")
    measurements = []
    page.on("request", lambda req: measurements.append(req.url) if req.url.endswith("/composition/diagnose") else None)
    form.locator("[name=theme]").fill("練習・夜")
    page.wait_for_timeout(450)  # Beyond the diagnostic input debounce.
    assert not measurements, "The theme triggered an extended diagnosis"
    hand_score = score.replace("CDEF", "C2D2")
    form.locator("[name=score_abc]").fill(hand_score)
    expect(measures).to_contain_text("密度 4（未較正）")
    assert measurements, "Editing the unselected score did not trigger a diagnosis"
    page.reload()
    expect(preview.locator("[value=score_abc]")).not_to_be_checked()
    expect(preview.locator("[value=lyrics]")).to_be_checked()
    preview.get_by_text("提案後の音数・モーラ密度",exact=True).click()
    expect(measures).to_contain_text("密度 4（未較正）")
    # A second tab gets the same in-progress consultation and its own selection.
    with page.expect_popup() as popup:
        page.evaluate("window.open(location.href, '_blank'); void 0")
    other = popup.value
    other_preview = other.locator("#studioPreview")
    other_preview.locator("[value=lyrics]").uncheck()
    other_apply = other_preview.get_by_text("この提案を下書きに使う",exact=True)
    expect(other_apply).to_be_disabled()
    other_preview.locator("[value=score_abc]").check()
    other.locator("[name=score_abc]").evaluate("(el, value) => {el.value=value;el.dispatchEvent(new Event('input',{bubbles:true}))}",score)
    apply = preview.get_by_text("この提案を下書きに使う",exact=True)
    decision_route = "**/studio/requests/*/decision"
    page.route(decision_route, lambda route: route.fulfill(status=503, json={"error":"retry-test"}))
    apply.click()
    expect(page.locator("#studioStatus")).to_have_text("retry-test")
    page.unroute(decision_route)
    preview.locator("[value=lyrics]").uncheck()
    expect(apply).to_be_disabled()
    assert client.tool("get_studio_request",id=request["id"])["status"] == "suggested"
    preview.locator("[value=lyrics]").check()
    apply.click()
    expect(form.locator("[name=lyrics]")).to_have_value(proposed["lyrics"])
    expect(form.locator("[name=score_abc]")).to_have_value(hand_score)
    other_apply.click()
    expect(other_preview).to_contain_text("採用した項目 · 歌いたい言葉")
    expect(other.locator("[name=score_abc]")).to_have_value(score)
    other.close()
    assert client.tool("get_studio_request",id=request["id"])["applied_fields"] == ["lyrics"]

    # Pair a current UI with a pre-field-list client; replaying its legacy
    # decision stays idempotent and must never invent an explicit list.
    page.locator("#questionForm [name=question]").fill("旧形式の相談")
    with page.expect_response(lambda r:r.url.endswith("/studio/requests") and r.request.method=="POST") as response:
        page.get_by_text("今の下書きで相談する",exact=True).click()
    ident=response.value.json()["id"]
    client.tool("suggest_in_studio", id=ident, reply="主題の提案", changes={"theme":"朝"})
    decide="id => api('/studio/requests/'+id+'/decision','POST',{decision:'applied'})"
    for _ in range(2):
        old=page.evaluate(decide,ident)
        assert old["status"]=="applied" and old.get("applied_fields") is None
    page.reload()
    expect(preview).to_contain_text("採用項目の個別記録はありません。")
    assert client.tool("list_jobs")==jobs
    print("PASS: advice-only, empty and identical proposals acknowledged, all-unchecked submission blocked, densities 1 → 2 → 4, edits preserved, concurrent and legacy decisions, no generation.")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--playwright-path")
    args=parser.parse_args()
    if args.playwright_path: sys.path.insert(0,args.playwright_path)
    from playwright.sync_api import sync_playwright
    src=Path(__file__).resolve().parents[2]
    def dll(name): return src/name/"bin/Release/net10.0"/(name+".dll")
    with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
        work=Path(tmp); data=work/"library"; descriptor=work/"connection.json"
        host=stack.enter_context(service(args.dotnet,dll("TheoriaCast.Music.Api"),
            ["--urls","http://127.0.0.1:0","--Music:Data",str(data),"--connection-file",str(descriptor)],work))
        wait_for(descriptor.exists,host)
        row=fixture(work,True)
        score=row["score"].replace("% intro","% verse")
        spec=row["job"]["spec"]
        spec.update(seconds=30, lyrics="[Verse]\nあさゆめ", score_abc=score, theme="練習")
        row.update(score=score, generation=None)
        row["track"]["provenance"].update(materials=["score.abc"],singing_check={"passed":True,"issues":[],"attempts":[]})
        seed(data,row)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1",0));port=sock.getsockname()[1]
        url=f"http://localhost:{port}"
        studio=stack.enter_context(service(args.dotnet,dll("TheoriaCast.Music.Atelier"),
            ["--port",str(port),"--profile",str(work/"profile")],work))
        wait_for(lambda: read_json(url+"/atelier/servers").get("servers")==[],studio)
        pw=stack.enter_context(sync_playwright());browser=pw.chromium.launch(channel="msedge",headless=True)
        stack.callback(browser.close)
        page=browser.new_page(locale="ja-JP");page.goto(url)
        page.locator("#importServer").set_input_files(descriptor)
        client=CodexClient(url);stack.callback(client.close)
        verify(page,client,row["track"]["id"],score)


if __name__=="__main__":main()
