"""Smoke-test optional virtual MIDI through an isolated Music server and Atelier. No hardware."""
import argparse
import base64
from contextlib import ExitStack
import json
from pathlib import Path
import socket
import tempfile
import time
import urllib.request

from provider_check import service, wait_for, read_json


def check(api, atelier, dotnet, enabled):
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder_name, ExitStack() as stack:
        folder = Path(folder_name)
        descriptor = folder / "connection.json"
        options = ["--urls", "http://127.0.0.1:0", "--Music:Data", str(folder / "data"),
                   "--connection-file", str(descriptor), "--server-name", "MIDI test"]
        if enabled:
            options += ["--Music:Midi:Enabled", "true", "--Music:Midi:Ports:0:Id", "check",
                        "--Music:Midi:Ports:0:Transport", "loopback",
                        "--Music:Midi:Ports:1:Id", "unused", "--Music:Midi:Ports:1:Transport", "alsa",
                        "--Music:Midi:Ports:1:Physical", "true", "--Music:Midi:Ports:1:BytesPerSecond", "1800"]
        server = stack.enter_context(service(dotnet, api, options, folder))
        wait_for(descriptor.exists, server)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        url = "http://localhost:" + str(port)
        ui = stack.enter_context(service(dotnet, atelier, ["--port", str(port), "--profile", str(folder / "profile"),
                                                        "--import", str(descriptor)], folder))
        wait_for(lambda: bool(read_json(url + "/atelier/servers")["servers"]), ui)
        headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}

        def rpc(method, params):
            req = urllib.request.Request(url + "/mcp", json.dumps(
                dict(jsonrpc="2.0", id=1, method=method, params=params)).encode(), headers)
            with urllib.request.urlopen(req, timeout=30) as response:
                if response.headers.get("Mcp-Session-Id"):
                    headers["Mcp-Session-Id"] = response.headers["Mcp-Session-Id"]
                data = response.read().decode()
            if data.startswith(("event:", "data:")):
                data = next(line[5:] for line in data.splitlines() if line.startswith("data:"))
            return json.loads(data)["result"]

        def call(name, **arguments):
            result = rpc("tools/call", dict(name=name, arguments=arguments))
            assert not result.get("isError"), result.get("content")
            return result.get("structuredContent") or json.loads(result["content"][0]["text"])

        init = rpc("initialize", dict(protocolVersion="2025-06-18", capabilities={},
                                      clientInfo=dict(name="MIDI test", version="0.1")))
        headers["MCP-Protocol-Version"] = init["protocolVersion"]
        names = {tool["name"] for tool in rpc("tools/list", {})["tools"]}
        assert {"get_music_versions", "mix_projects", "remaster_track"} <= names
        midi = sorted(name for name in names if name.startswith("midi_"))
        assert len(midi) == (10 if enabled else 0), midi
        if not enabled:
            print("PASS: MIDI is opt-in")
            return
        ports = call("midi_list_ports")
        assert ports["version"] == "0.1.1" and ports["ports"] == [
            {"port": "check", "transport": "loopback"},
            {"port": "experimental-unverified:unused", "transport": "alsa"}]
        session = call("midi_open", **ports["ports"][0])["session"]
        result = call("midi_send", session=session, events=[dict(type="note_on", channel=1, note=60, velocity=80)])
        assert result["ok"] and result["sent"] == 1
        assert not call("midi_send", session=session, events=[])["ok"]
        file = bytes.fromhex("4d546864000000060000000100604d54726b0000000800803c0000ff2f00")
        assert call("midi_play_smf", session=session, smf_base64=base64.b64encode(file).decode())["ok"]
        for _ in range(50):
            result = call("midi_status", session=session)
            if result["playback"] != "playing":
                break
            time.sleep(.02)
        assert result["playback"] == "completed" and result["sent"] == 2
        for name in ("midi_stop", "midi_all_notes_off", "midi_panic"):
            assert call(name, session=session)["ok"]
        assert call("midi_reset", session=session, mode="xg")["ok"]
        assert call("midi_close", session=session)["state"] == "closed"
        print("PASS: all ten MIDI operations over Atelier MCP")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("api", type=Path)
    parser.add_argument("atelier", type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    for enabled in (False, True):
        check(args.api.resolve(), args.atelier.resolve(), args.dotnet, enabled)
