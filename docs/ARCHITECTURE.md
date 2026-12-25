# RSTT architecture

RSTT is a Windows x64, local-first WPF application. Its recognition path is input-driven and bounded from the Windows audio callback through the UI and the pending text.

```text
Windows render endpoint
  → NAudio WASAPI callback
  → ArrayPool-backed packet copy + TryWrite
  → bounded raw-packet channel (512)
  → downmix + direct incremental resample to 16 kHz mono
  → normalized-audio queue (at most 60 seconds)
  → versioned named-pipe protocol
  → exactly one isolated sherpa or whisper.cpp CPU/CUDA worker
  → bounded ordered result channel (128)
  ├─ ITranscriptCommitPolicy + CaptionHistory
  │    → typed snapshot and zero-or-more TranscriptCommit values
  │    → final updates immediately; partial UI coalesced to 20 Hz
  └─ PendingPasteBuffer
       → waits for the paste shortcut
       → clipboard copy and one Shift+Insert into the focused application
```

## Assembly ownership

| Project | Responsibility |
| --- | --- |
| `RSTT.Core` | Contracts, settings, model/compute metadata, state machine, transcript policies, caption history |
| `RSTT.Audio` | Device enumeration, WASAPI capture, pooled packet transport, conversion, metering |
| `RSTT.Speech` | Embedded catalog, model lifecycle, descriptor factory, worker clients |
| `RSTT.Sherpa.Worker` | Versioned isolated sherpa-onnx CPU worker |
| `RSTT.Sherpa.Cuda12.Worker` | Optional isolated sherpa CUDA 12/cuDNN 9 worker |
| `RSTT.Whisper.Worker` | Versioned isolated whisper.cpp CPU worker |
| `RSTT.Whisper.Cuda12.Worker` | Optional isolated whisper.cpp CUDA 12 worker |
| `RSTT.Input` | Clipboard access and the paste command, with focus checks |
| `RSTT.Infrastructure` | App paths, atomic settings, compute probes, performance monitor, rolling logs |
| `RSTT.App` | WPF shell, view model, coordinator, caption window, tray, and hotkeys |

Core is UI-independent. Sherpa and Whisper native state exists only in the
selected worker process. CPU and CUDA binaries are side by side and never load
into the WPF process. WPF objects remain inside App.

## Callback and backpressure rules

The WASAPI callback may copy the incoming packet into an `ArrayPool<byte>` buffer and perform a non-blocking `TryWrite`. It may not resample, allocate large intermediate arrays, decode, write per-packet logs, call WPF, or wait for a consumer.

One worker owns downmix/resample/RMS work. The meter is capped at 25 Hz. Speech is never dropped silently: if recognition falls more than 60 seconds behind, or the raw channel fills up, the session ends with an error that says so.

The coordinator sleeps while no normalized chunks exist, and the native worker
blocks on its named pipe. `IsReady`/`Decode` loops run only after genuinely new
audio is accepted or during one deliberate endpoint flush.

## Recognition cadence and model profiles

`StreamingRecognitionProfile` records chunk/lookahead/expected latency, cache-aware versus buffered behavior, and recommended threads. The recommended 560 ms Nemotron profile is cache-aware. Parakeet's 1120 ms profile is buffered and materially more CPU-intensive on the test machine.

The worker accepts normalized audio incrementally and asks the selected runtime
to decode only while work is ready. Online sherpa endpointing is off, because its
resets lost words during pauses; Stop adds silence and drains the stream instead.
Offline sherpa and Whisper use Silero VAD in the same worker with strictly
bounded 200/500 ms context and a 20-second maximum segment. Decode time and
credited audio duration are returned as typed performance messages.

## Session lifecycle

`RecognitionCoordinator` serializes start, stop, reload, and unload operations and validates transitions through `TranscriptionSessionStateMachine`.

1. A start resets transcript/session state and creates a new generation ID.
2. The engine stream starts before capture.
3. The audio, result, and UI workers belong to that generation.
4. Every audio chunk, result, caption, commit, and paste request carries the
   generation; stale results are ignored.
5. Stop enters `Completing` while final commits are still accepted, stops
   capture, drains conversion/normalized audio, drains that audio into the
   recognizer, calls the real `OnlineStream.InputFinished()`, decodes and emits
   the terminal result, drains the result worker, and only then
   marks the generation stopped.
6. A ten-second overall deadline hard-cancels only the incomplete stage and
   records its exact name.
7. The loaded recognizer remains warm for the next start.
8. A model reload happens only after the active session has stopped.

State access is protected separately from the asynchronous lifecycle semaphore so a faulting worker cannot race a user stop transition.

## Health diagnostics and recovery

The performance monitor exposes process CPU, working set, managed heap/GC, thread count, callback rate, queue depth/duration/age, dropped audio, decode P50/P95/max, RTF, result/UI/paste rates, provider, model, and device.

The lightweight health check runs once per second. If fresh audio and a speech-level signal continue but no recognition result arrives for five seconds, it writes one rate-limited diagnostic with queue, decode, CPU, provider, and model context.

If a native recognition call throws, a session permits exactly one controlled stream reset. Unfinished words already on screen are moved to the pending-paste text first, so they are not lost. A second failure crosses the session boundary, stops recognition, and surfaces an error; there is no restart loop. The user can start listening again from that error.

The worker protocol strictly alternates requests and responses. A request that is cancelled or broken midway leaves the pipe out of step, so that worker is never used again: the next stream reset or start replaces its process. A fault reported by a worker is a complete response and keeps the worker.

Stopping always ends in `Stopped`, even when the engine fails or exceeds the ten-second limit. On exit, `ShutdownSequence` saves settings first, then stops listening and releases services, each with its own time limit.

## Audio devices

`WasapiLoopbackAudioCaptureService` keeps one audio stream per session while the device
beneath it changes. It captures the device the user picked, or the Windows default while
that is not connected or none is picked. `WindowsAudioEndpoints` reports device changes;
the service waits 250 ms for them to settle, releases the old device, and opens the next.
Without a device the session waits, retrying every two seconds, and recognition hears
silence. Only a start without any device is an error.

## Transcript and caption contract

Loopback capture delivers no packets while nothing plays. `AudioPauseFiller` then
continues the stream with up to three seconds of silence, because a recognizer
releases its newest words only after hearing what follows them. `AudioLevelMeter`
returns to zero for the same reason.

Streaming models emit word pieces. A paste during speech leaves the last word
pending until it has not changed for 1.5 seconds, unless it is the only text
waiting. Pasted text is never retracted: if a pasted word is revised or grows, the
next paste starts with the following word. `PasteFormatting` ends each paste with a
space, except after scripts written without spaces, and drops punctuation that
arrives after its sentence was pasted. "Show stable text only" shows words that
two hypotheses in a row agree on, or all text that has not changed for 1.5 seconds.

One result worker owns hypothesis ordering. `ITranscriptCommitPolicy` produces
`TranscriptSnapshot` plus zero-or-more `TranscriptCommit` values. The app uses
`FinalOnlyCommitPolicy` for every model: a partial stays revisable until it is final
or the user pastes it. Text waits in `PendingPasteBuffer`, in memory only, until it is
pasted or cleared.

`CaptionHistory` stores at most 100 finalized segments and one current partial. The visible overlay further limits rendered segments to its configured line count. Updating a partial replaces the prior partial.

## Model installation boundary

`LocalModelManager` is the only runtime component with a network path. It:

- reads an embedded, versioned catalog;
- stages artifacts under `Models\.downloads\<model-id>`;
- resumes with a validated HTTP Range response;
- uses `ResponseHeadersRead` and a pooled 256 KiB buffer;
- throttles progress publication to roughly 13 Hz;
- verifies exact bytes and SHA-256;
- checks disk headroom and safe relative paths;
- writes the manifest last; and
- promotes the completed directory without exposing a partially valid model.

“Use this model” selects and warms the active model without changing the persisted
default. “Start with this model” is a distinct operation. A listening-time switch confirms
with the user, completes the controlled stop/flush, loads the new engine through
`ISpeechEngineFactory`, and restarts only after load succeeds. The active
recognizer is unloaded before active files are deleted or replaced.

## Focus and local-data boundaries

The caption overlay is `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, uses
`ShowActivated=false`, and does not use activation toggling tricks. A paste goes to
the window that was in front when the shortcut was pressed; if the focus changes or a
key is still held, nothing is sent and the text stays pending.

Raw audio, partial hypotheses, and caption objects are transient. Settings are atomically replaced. Logs contain operational metadata but not raw audio or full conversations.
