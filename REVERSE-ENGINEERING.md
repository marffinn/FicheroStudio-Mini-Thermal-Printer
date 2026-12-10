# Reverse-engineering plan — Crafts & Co 4777 (firmware V1.08)

> Goal: turn Fichero Studio's best-guess probes into a **verified** print pipeline for the V1.08 firmware.
> Status input: `PROTOCOL-NOTES.md` (confirmed vs unverified) and the current diagnostics build (timings, FF01 capture, FF03 pacing, Save LOG).
> Rule: **change one variable per run**, keep paper loaded, and save the LOG plus a photo of the printed output for every experiment.

## 0. Evidence we already have

| Fact | Confidence | Source |
| --- | --- | --- |
| Printer advertises `CRAFTS&CO\|4777_BLE`, address `5E:55:09:0B:03:52` | Confirmed | BLE Explorer export |
| Services: `FF00` (FF01 notify / FF02 write / FF03 notify), `18F0` (2AF0 notify / 2AF1 write), `E7810A71…` vendor, `BEF8D6C9…`, `49535343-FE7D…` (+ `1E4D…`, `ACA3…`) | Confirmed | BLE Explorer export |
| Status query `10 FF 40` answered `00` | Confirmed | V1.08 log |
| Model query `10 FF 00 E0` **timed out** | Confirmed negative | V1.08 log |
| Printer emits ASCII `ER…` responses on FF01 | Observed | V1.08 log / code |
| Job framing, init, feed, raster encoding, chunking, FF03 `01 01` meaning | **Unverified** | — |

The two confirmed data points are important: the control channel responds, so the link is real; the model query timing out means at least one "known" command from another firmware is wrong for V1.08.

## 1. Ground truth first: capture the vendor app (highest value)

Nothing else beats having the exact bytes the working app sends.

1. Android (most vendor apps):
   - Enable **Developer options → Enable Bluetooth HCI snoop log**.
   - Force-stop the vendor app, start capture, print one known image and one feed, stop.
   - Generate a bug report (`Developer options → Take bug report`) and pull `btsnoop_hci.log`.
2. Open the capture in **Wireshark** (Bluetooth HCI / ATT dissectors). Export, per print, the ordered list of ATT `Write Command`/`Write`/`Notification` payloads with timestamps and the write mode + handle.
3. If the vendor app is iOS/macOS, use Xcode **PacketLogger**; if Windows-only, use `btmon`/Wireshark on Linux with a supported adapter.
4. If no capture is possible: use **nRF Connect** and manually replay candidate sequences against the printer, logging responses.

**Deliverable:** a `captures/` folder with the snoop file, an extracted hex timeline (`.txt`/`.json`), and the exported GATT map. This becomes the benchmark the app must reproduce byte-for-byte.

## 2. Mine the app's new telemetry (no protocol changes yet)

The current image test already logs everything needed to test the timing hypotheses.

1. Run **baseline** image test on the standard test label → **Save LOG**.
2. Run **FF03 paced** image test with the same label/paper → **Save LOG**.
3. Write a small parser (PowerShell or Python; see `tools/analyze-log.ps1` idea below) that extracts:
   - `IMAGE TEST: Sending N raster chunks`
   - `IMAGE TEST WRITE […] T+start..end`, `duration`, `bytes`, `status`
   - `IMAGE TEST CHUNK PACING … T+start..end`
   - `NOTIFY RX [FF0x…] T+… Hex=…`
   - `IMAGE TEST FF03 PACING …`, `FF03 PACING SIGNAL … sequence=…`
   - `IMAGE TEST DIAGNOSTICS: exact FF03 01 01 events during print=…`
4. Compute per-run metrics and compare:
   - chunks vs. exact `01 01` event count (does the printer emit one per chunk?);
   - gap between write completion and next write; pauses vs. FF03 events;
   - write duration distribution (does a long write coincide with a feed pause?);
   - total transfer time and whether feeding was continuous.

**Hypothesis tests**
- If `01 01` count ≈ chunk count and paced mode removes pauses → strong evidence the printer gates each chunk (still needs vendor capture to confirm meaning).
- If count ≫ chunks → `01 01` is periodic housekeeping, not per-chunk pacing.
- If paced mode produces `01 01` timeouts after chunk 1 → the event is not tied to chunk consumption; stop using it for pacing.

## 3. Isolate the raster format (needs small code knobs)

Add experiment switches behind the existing UI (dropdowns/checkboxes) so no rebuild is needed per run:

| Knob | Values to test | Why |
| --- | --- | --- |
| Compression | ZLIB stored blocks (current) / raw DEFLATE dynamic / **no compression** | Is the printer's zlib window/decompressor stricter than assumed? |
| Header | as-is / width in dots / little-endian / no header | Confirm `1F 10` + 4 fields |
| Bit polarity | 1 = black / 1 = white | Fix inverted output |
| Bit order | MSB-first / LSB-first | Fix mirrored/striped output |
| Row stride | 48 bytes (384/8) | confirm |
| Chunk size | 20 / 100 / 180 / 244 bytes | MTU / buffer limit |
| Write mode | `WriteWithoutResponse` / `Write` | Which does the printer need? |
| Target characteristic | FF02 / `2AF1` / `BEF8D6C9…` / `49535343-1E4D…` | Multiple transport stacks are present |

**Test images (deterministic, easy to verify on paper):**
1. all white; 2. all black; 3. 8 vertical 1-dot lines at x = 0, 48, 96, …; 4. horizontal 1-dot lines every 10 rows; 5. checkerboard 8×8; 6. numbered bands + border; 7. the current text label.

Print each, photograph, and compare against an expected bitmap. Bisect one knob at a time; record which combination the printer renders pixel-exact.

**High-value hypothesis:** `18F0`/`2AF1` + `49535343-FE7D…` are the classic "thermal printer write / notify" pair used by many BLE printers, while `BEF8D6C9…` and the `49535343` chars suggest a transparent-UART stack. V1.08 may route print data somewhere other than FF02. Test the same job on `2AF1` and watch `2AF0`/`BEF8D6C9…`/`49535343…` notifications.

## 4. Decode commands, one probe per run

Add a **raw command sender** to the UI first (characteristic dropdown + hex input + response log). Then probe with the app's own logging and Save LOG:

1. **Model/version**: try external-implementation candidates (e.g. variants of `10 FF …`, `1F 11`/`1F 12`, `10 FF 20/30`) until one answers; record exact request/response and timing.
2. **Errors**: induce a safe, reversible error (no paper / cover open) and capture the full `ER…` payloads — map error strings to conditions. Never send random bytes blindly.
3. **Feed**: sweep `1B 4A nn` (e.g. 10/20/40/50/FF) and measure actual feed distance in dots after each; compare with ESC/POS expectations (ESC J n = feed n dots).
4. **Alternate raster command**: test `GS v 0`-style (`1D 76 30 …`) and other known thermal-printer commands on the same image; compare result with the `1F 10` path.
5. **Init semantics**: the 12 zero bytes may be an AT-style wake-up or a clear-buffer command; test 0/1/12/13 bytes and observe FF01/FF03 responses and feed.

## 5. Validate, then lock in

1. **Job capture/replay**: record all FF02 (or alternate) writes with timestamps into a `.json`/`.bin`; add a "replay capture" button. If a vendor capture replays correctly through the app, the transport is solved — then bisect only the remaining bytes.
2. **Success detection**: define "printed" from FF01 responses (`ER` absent, ack present?) and feed behaviour; stop treating BLE write success as print success.
3. **Regression corpus**: `captures/<date>-<experiment>/` containing LOG, photo, protocol notes delta, and the toggles used.
4. Update `PROTOCOL-NOTES.md` after every confirmed finding and mirror it in the index.

## 6. Concrete next code changes (ranked)

1. **Raw command sender** — picks a discovered characteristic, sends hex, logs `TX`/`RX` with timestamps. Unlocks phases 4 and 5.
2. **Raster experiment knobs** — compression/header/polarity/bit-order toggles; keep the current defaults untouched.
3. **Target-characteristic + chunk-size + write-mode selectors** for the image probe.
4. **Job recorder / replayer** — byte-exact reproduction of a captured session.
5. **Log parser script** (`tools/analyze-log.ps1`) — turns a saved `.log` into the metrics table above.
6. **Deterministic test-pattern generator** — the seven images above as a selectable source in `CraftsCoRasterEncoder`.

## 7. Experiment matrix (fill in as results arrive)

| # | Date | Mode | Encoder | Chunk | Target | Vendor capture? | Printed? | Feed continuous? | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | | baseline | stored ZLIB | 100 B | FF02 | no | | | |
| 2 | | FF03 paced | stored ZLIB | 100 B | FF02 | no | | | |
| 3 | | baseline | raw | 100 B | FF02 | no | | | |
| 4 | | baseline | stored ZLIB | 100 B | 2AF1 | no | | | |
| 5 | | replay | vendor | — | ? | yes | | | |

## 8. Success criteria

- Vendor-app capture is reproduced byte-for-byte (or the remaining differences are explained) and prints correctly.
- Pixel mapping is proven with the deterministic images (polarity, bit order, stride, dimensions).
- Feed distance is predictable from the command argument.
- `ER…` responses are mapped to real conditions.
- FF03 `01 01` has an evidence-backed meaning (or is explicitly ruled out as pacing).

## 9. Safety

- Prefer captured traffic over guessing; never fuzz unknown opcodes on real hardware.
- Keep one variable per run and save the log before changing anything.
- No firmware update/downgrade/reset features exist here — do not attempt them.
