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
