# Virtual MIDI Provider 0.1.0 — MCP interface / 仮想MIDIポート仕様

This is the normative contract for the optional Music MCP provider. Version 0.1.0 belongs to this provider independently of the Music release. The Music server owns the ports and the clock. The Atelier gateway forwards the same authenticated client operations. No guest network, remote shell, arbitrary file name, socket address or device name is accepted from a tool caller.

## Calls

Arguments are a single JSON object. Names are case sensitive. Unknown, duplicate, missing and out-of-range fields are errors. All numbers below are integers. `session` is the opaque capability returned by open. Keep it private. One trusted client group shares one server. Only one session can own its output at a time. A second open fails with `busy`. A closed session can be queried until the next open. Restarting the host invalidates all handles. Never retry a write automatically.

| Operation | Required arguments | Effect and result |
| --- | --- | --- |
| midi_list_ports | none | `ports` lists configured logical `port`, `transport` pairs. Availability is checked on open. |
| midi_open | port, transport | Exact match. Opens a journal and the selected endpoint. Returns session and state. |
| midi_send | session, events | 1–256 ordered events, validated together before the first write. Only while idle. |
| midi_play_smf | session, smf_base64 | Validate a complete file, persist it under its digest, schedule it once, return immediately. Poll midi_status through completion. |
| midi_status | session | Snapshot. Includes playback result and last failure even after an asynchronous fault. |
| midi_stop | session | Interrupt playback and silence all channels. Idle is a no-op. |
| midi_all_notes_off | session | Send CC123=0 on channels 1–16. Playback can continue. |
| midi_panic | session | Cancel playback, then send CC64=0, CC120=0, CC123=0 on each channel. |
| midi_reset | session, mode | Interrupt and silence, then send the requested gm, xg or gs reset. |
| midi_close | session | Stop, silence, close handles and finish the journal. Release even after failure. |

All operations return `{ok, version, ...}`. Successful session calls include `session, port, transport, state, sent, playback, smf_sha256, error`. State is idle, playing, faulted or closed. Playback is none, playing, completed, stopped or failed. Sent is the number of complete messages acknowledged by the transport, including safety messages. A successful start does not certify delivery. Completion waits through the end-of-track tick. Scheduled cleanup on natural completion is the responsibility of the score. Use panic or close to silence remaining notes.

Failure returns `ok:false` and `error:{code,message}`. Codes are invalid_input, unknown_port, invalid_session, busy, open_failed, transport_failed, journal_failed, invalid_smf and faulted. After a write, link or journal fault, stop scheduling, retain the failed state and require close before reuse. A partial write may have reached the receiver. No automatic reconnect, replay, transport substitution or fallback. The MCP protocol can also reject unauthenticated, oversized or malformed requests before dispatch.

## Events

- `{"type":"note_on","channel":1,"note":60,"velocity":90}` or note_off with the same fields.
- `{"type":"cc","channel":1,"controller":7,"value":100}`
- `{"type":"program_change","channel":1,"program":0}`
- `{"type":"pitch_bend","channel":1,"value":8192}` (unsigned 0–16383, centre 8192).
- `{"type":"sysex","hex":"F0 43 10 4C 00 00 7E 00 F7"}`. Hexadecimal pairs, optional spaces. A single complete F0…F7 frame, 7-bit payload, up to 65,536 bytes. No manufacturer rewriting.

Channels are 1–16. Note, velocity, controller, program and ordinary values are 0–127. Direct batches are limited to 1 MiB of wire bytes. Check equipment compatibility before sending SysEx. A reset changes the state of the entire destination.

## SMF and timing

Formats 0 and 1, 1–128 tracks, positive PPQN division, 4 MiB input, at most 100,000 records and 24 hours. Merge by absolute tick, track index, then event order. Include all channel voice messages and complete F0 SysEx. A running status is valid only within a track, after a channel status. Meta events other than tempo and end-of-track are metadata. Reject malformed lengths, invalid data, missing end markers, split or escaped SysEx, SMPTE timing and independent format 2 sequences before playing. No partial playback on parse failure.

Tempo starts at 500,000 microseconds per quarter note. FF 51 changes affect the interval *after* the event. Accumulate integer tick × tempo products before division. Use an absolute monotonic clock. Late messages retain their order and are logged with their actual times. The scheduler is soft real-time.

## Host configuration and transport boundary

Disabled by default. Configure Music:Midi:Enabled and Music:Midi:Ports (an array of objects with Id, Transport and, where required, Target) on the host. Id is a unique short alias. Transport names:

- loopback — a managed test receiver. No equipment is contacted.
- alsa — Linux x64 ALSA sequencer output to a configured writable virtual or hardware client:port. Recheck the numeric destination before connecting. Use a dedicated endpoint.
- qemu — Linux Unix-domain stream to the listening QEMU serial chardev. Target is an absolute local socket path. The receiver must expect raw MIDI bytes. Do not configure a network adapter. This is a byte bridge, not emulation of proprietary handshake protocols.

Transport timing note (0.1.0 verification). A burst accepted by the socket overran the test UART. Only the qemu backend will pace writes in groups of at most three bytes with at least a millisecond for each group, including the final group. Use a receiver set for 38,400 baud or higher, 8N1, no flow control. This changes time spent sending dense passages, large SysEx and safety messages. The schema, message order, absolute deadlines and log format stay unchanged. A message in flight completes before stop can take effect. Check receiver captures independently.

The port factory creates one output with check, write and dispose operations. Backends must report short writes, backpressure and disconnects. A future native Windows port can implement the same boundary. Success means the receiver accepted the loopback bytes, ALSA accepted the event, or the local socket accepted the entire frame. MIDI and a raw serial stream provide no proof of sound production. Validate guest receipt and WAV separately.

Each open creates a private session directory below the Music data directory under `midi`. Append ordered JSON Lines with UTC, elapsed microseconds, configured destination, sequence, original SMF SHA-256, tick, target time, actual dispatch time, hex bytes, write intent and transport receipt or failure. An unmatched intent is indeterminate. The exact SMF is retained for replay. Keep records local and restrict access to the service account. Do not publish logs or connection settings.

Changes to this contract require an impact assessment for tool schemas, clients, saved records, timing and transports before implementation.

## ホスト設定と再検証

この機能は開発版でのみ試験する。既存のAPIと同じ認証を使用する。音源を共有する信頼済みの利用者に限定し、作業ごとに閉じる。セッションを失った場合に他人のセッションを強制取得する操作はない。サーバー終了時に停止とクローズを試みる。

1. [音のアトリエの手順](../../src/TheoriaCast.Music/README.md)でまず loopback を確認する。複数の候補を登録する場合、APIホストの Music:Midi:Ports 配列に一意な Id と Transport の組を加える。設定変更は起動時に反映する。送信先を変える場合は、現在のセッションを閉じ、一覧から選び直す。
2. ALSA では libasound.so.2 とシーケンサーへのアクセス権が必要。受信用の仮想ポートまたは実機を用意し、ホストで `aconnect -o` から接続先を確認する。Transport は `alsa`、Target は数字の `client:port`。ポート番号が変わる機器では起動ごとに確認する。送信元ポートは open から close まで保持する。実機にテスト用のSysExを無断で流さない。
3. シリアルは QEMU 側で `-chardev socket,id=midi,path=<private-socket>,server=on,wait=off -serial chardev:midi` に相当する専用の片方向受信口を用意する。Transport は `qemu`、Target はそのソケットの絶対パス。ゲスト側にNICは不要。ホストで作成したALSAポートを経由する必要はなく、同じMCP操作でシリアルを直接選べる。送信先の設定ファイルやログを配布物に入れない。
4. ステータスが faulted なら error とログを確認し、close 後に接続先を点検する。intent に対応する receipt がなければ再送可否を人が判断する。受信側で発音が残った場合は音源側でも停止を確認する。

### Probe for an isolated receiver

Build the Music solution in Release. Run the Music test executable with `--midi-check` for the managed loopback, interrupted playback and injected errors. On Linux this also exercises a disconnected Unix socket. Run `python src/TheoriaCast.Music/checks/midi_check.py <API-DLL> <Atelier-DLL>` with the built assemblies to verify opt-in discovery and all ten operations over MCP.

On Linux x64 with ALSA development headers, compile [midi_capture.c](../../tests/TheoriaCast.Music.Tests/midi_capture.c) using `cc midi_capture.c -o midi-capture -lasound`. Run it in an empty private directory, note the printed destination, then run the test executable with `--midi-probe alsa <client:port> <new-directory>`. Use only the dedicated test receiver. For the serial test use `--midi-probe qemu <private-socket> <new-directory>` with a raw UART capture in a disposable guest. Compare the capture byte for byte with `expected.bin`. The probe includes a device reset, a long SysEx and the automatic panic on close. It must never target a working instrument.

In the session's events.jsonl, match intent and receipt by sequence. For SMF events compute dispatch lateness as actual_us minus due_us. Compute interval jitter as the absolute difference of adjacent latenesses within each run. The capture file ticks contains CLOCK_MONOTONIC microseconds on the same Linux host as the ALSA sender. Subtract origin_us from the open record and dispatch_us from each receipt to obtain receive latency. These figures exclude synthesizer and audio buffering.

References: [ALSA MIDI event codec](https://www.alsa-project.org/alsa-doc/alsa-lib/group___m_i_d_i___event.html), [ALSA sequencer events](https://www.alsa-project.org/alsa-doc/alsa-lib/seq__event_8h_source.html), [QEMU character devices](https://www.qemu.org/docs/master/system/invocation.html).
