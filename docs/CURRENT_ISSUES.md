# Known limits and open work

Updated 2026-12-24. The measurements that used to be here are in
[Performance](PERFORMANCE.md) and the [July 2026 report](HARDENING_REPORT.md).

## Not verified since the latest changes

- CUDA recognition, and Whisper with a real model, after the worker recovery changes.
- Unplugging a real playback device while listening. Switching between connected
  devices was checked with real hardware; losing one was only simulated.
- A 30-minute run with continuous speech.

## Known limits

- The full clean/fast/quiet/accented/multilingual speech set has not been run, so
  Qwen3-ASR and both Whisper profiles remain Preview.
- Parakeet TDT and Moonshine Tiny/Base cannot be installed yet: their files are not
  pinned and validated.
- Whisper is not realtime on the CPU of the test machine.
- An application must support normal clipboard paste (Shift+Insert).
- The full CUDA release archive is larger than GitHub's 2 GiB limit per file.
