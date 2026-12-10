Fichero Studio — image printing application feature patch

Adds a dedicated image-printing window to the existing WPF application.
Features: image loading (PNG/JPEG/BMP/TIFF/GIF), 384-dot raster conversion,
Floyd-Steinberg / ordered / threshold modes, brightness, contrast, inversion,
continuous vs sticky-label profiles, persistent manual feed calibration, and
printing through the existing BLE transport.

Apply the accompanying git patch from the repository root. This patch is based
on the master source inspected for this conversation. The transport remains
100-byte WriteWithoutResponse chunks with the proven 40 ms delay and final
AA/OK acknowledgement check. The only hardware-tested feed value remains
ESC J 80; other feed values require physical validation.
