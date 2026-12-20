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
- qemu — Linux Unix-domain stream to the listening QEMU serial chardev. Target is an absolute local socket path. The receiver must expect raw MIDI bytes. Do not configure a network adapter. This is a byte bridge, not emulation of proprietary handshake or baud protocols.

The port factory creates one output with check, write and dispose operations. Backends must report short writes, backpressure and disconnects. A future native Windows port can implement the same boundary. Success means the receiver accepted the loopback bytes, ALSA accepted the event, or the local socket accepted the entire frame. MIDI and a raw serial stream provide no proof of sound production. Validate guest receipt and WAV separately.

Each open creates a private session directory below the Music data directory under `midi`. Append ordered JSON Lines with UTC, elapsed microseconds, configured destination, sequence, original SMF SHA-256, tick, target time, actual dispatch time, hex bytes, write intent and transport receipt or failure. An unmatched intent is indeterminate. The exact SMF is retained for replay. Keep records local and restrict access to the service account. Do not publish logs or connection settings.

Changes to this contract require an impact assessment for tool schemas, clients, saved records, timing and transports before implementation.
