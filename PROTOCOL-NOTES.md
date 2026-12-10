# 4777 protocol notes (known vs unverified)

## Confirmed from the user's BLE Explorer export

- Local name: `CRAFTS&CO|4777_BLE`
- BLE address: `5E:55:09:0B:03:52`
- Advertised service: `E7810A71-73AE-499D-8C15-FAA9AEF0C3F2`
- GATT service `FF00`: `FF01` Notify, `FF02` Write/Write Without Response, `FF03` Notify
- GATT service `18F0`: `2AF0` Notify, `2AF1` Write/Write Without Response
- Vendor characteristic `BEF8D6C9-9C21-4C9E-B632-BD58C1009F9F`: Write/Write Without Response/Notify
- Vendor service `49535343-FE7D-4AE5-8FA9-9FAFD205E455`: notify/write characteristics
- Owner reports firmware V1.08.

## External implementation findings

The public Home Assistant integration's 2026-11-19.2 changelog added a Crafts&Co 4777 profile. It says the profile selects BLE raster format and print commands from advertisement and firmware model, including compressed raster on the older variant. It reports successful printing, standalone feed and a Designer image on V3.20. The changelog does not claim V1.08 was hardware-tested.

## Not yet verified for V1.08

- Which firmware branch V1.08 selects.
- Exact job-open/close commands.
- Compression codec and raster framing.
- Width/height limits, chunk size and pacing.
- Whether FF00/FF02 is the actual print data path on this firmware (the characteristic is present and writable, but this alone does not establish protocol semantics).

Do not send print data until these are established from the V1.08 implementation or captured known-good app traffic.


## Diagnostic revision (2026-12-09)

- The image test's prior ZLIB encoder wrote a `28 15` header but delegated raw DEFLATE generation to .NET `DeflateStream`, whose window size was not explicitly constrained to the advertised 1 KiB. That combination was not proven compatible.
- The diagnostic encoder now emits DEFLATE stored blocks inside the same ZLIB wrapper, with Adler-32. Stored blocks use no LZ77 back-references, so they cannot exceed the 1 KiB window. This intentionally increases frame size; it is a controlled compatibility test, not an optimized final encoder.
- The raster frame remains `1F 10`, followed by big-endian stride (48 bytes), rows (260), compressed-payload length (32-bit), then ZLIB payload.
- The image test now logs the frame header and captures FF01 notifications during the test. An `ER` response is treated as a printer-reported error; other responses are logged raw and are not assumed to prove successful printing.
- FF03 event payloads are logged as unverified raw events. Their meanings are not assumed to be flow-control credits or battery percentage on V1.08.
- The application still uses the existing 100-byte writes and 40 ms pacing. This is retained as a controlled baseline; FF03-based flow control is not implemented without protocol evidence.
- The `10 FF 00 E0` model query timed out on the supplied V1.08 log, while `10 FF 40` returned `00`. A different model-query command exists in an external implementation, but it has not been substituted because V1.08 behavior is unverified.
- Build validation could not be run in this environment because the .NET SDK is unavailable. The project must be built and the diagnostic image test run on Windows before treating this revision as validated.

## Transfer-timing diagnostic revision (2026-12-09)

This revision adds measurement only; it deliberately does not change the print protocol or BLE pacing.

- The image-test run starts a `Stopwatch` clock and timestamps every FF02 write start/completion, including payload length, write mode (`WriteWithoutResponse`), result status, and write duration.
- Every raster chunk also logs its frame offset, length, transfer timestamp, and the configured 40 ms post-write delay.
- Every received notification (FF01 and FF03) is timestamped against the same print-test clock, allowing notification events to be correlated with raster writes.
- At connection and again at print-test start, the app logs connection status and FF02 characteristic properties. This project targets a Windows SDK surface where `BluetoothLEDevice` has no `GattSession` instance property, so this revision does not report a negotiated ATT MTU.
- FF02 characteristic properties are logged so `Write` and `WriteWithoutResponse` support can be seen alongside the actual selected write mode.

The 100-byte chunk size, `WriteWithoutResponse` mode, 40 ms post-write delay, START/INITIALIZATION/RASTER/STOP sequence, and raster encoder are unchanged. FF03 event meanings remain unverified. In particular, `01 01` is not treated as a credit or flow-control signal by this revision.

The timestamps should reveal whether the printer's repeated feed pauses line up with long write completions, long gaps between writes, or FF03 notifications. Only after reviewing that evidence should pacing or protocol sequencing be changed.

## Diagnostics log export

The WPF diagnostics panel includes a **Save LOG** button. It exports the complete current `LogBox` contents through the standard Windows Save File dialog as UTF-8 text, preserving timestamps and BLE write/notification timing entries. The export is user-initiated; no log file is written automatically.

## Experimental FF03-paced transfer revision (2026-12-09)

This revision adds a selectable experimental transfer mode while retaining the fixed-delay baseline.

- The default mode remains the previous 100-byte `WriteWithoutResponse` raster transfer with a 40 ms delay between chunks.
- The optional **FF03 paced (experimental)** mode sends the first raster chunk, then waits for a new exact two-byte `FF03 01 01` notification before sending each subsequent chunk.
- The notification sequence is sampled immediately before each write. Events already observed before that write do not satisfy its wait, preventing an old queued notification from being reused as a pacing signal.
- If no new exact `01 01` notification arrives within 300 ms, the experimental mode logs a timeout and switches the remainder of that raster transfer to the baseline 40 ms delay. It does not abort the print job.
- Other FF03 payloads remain diagnostic-only. The exact `01 01` packet is still not proven to mean “ready”, “acknowledged”, or “send next chunk” on firmware V1.08. This mode tests a timing correlation, not a confirmed protocol implementation.
- The raster encoder, 384 × 260 dimensions, frame header, 100-byte chunk size, START/INITIALIZATION/STOP commands, and post-transfer delays are unchanged.
- The log records the selected mode, exact `01 01` event sequence/timestamps, each chunk, pacing waits/timeouts, fallback, and the total exact `01 01` event count observed during the print.

Compare the baseline and experimental modes using the same test image and paper stock. Record whether feeding becomes continuous and whether the vertical proportions improve. A successful BLE write still does not establish that the printer accepted or correctly decoded the job.
