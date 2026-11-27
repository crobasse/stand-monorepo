Place your Windows printer driver installer here (e.g. Fujifilm Frontier-S DX100 Windows driver).

Binary driver archives (*.zip, *.exe, *.msi) are gitignored to keep the repository lightweight.

Expected archive for Fujifilm Frontier-S DX100:
  Filename: printer_driver_v4.7.0_for_win.zip
  SHA-256 : 6b0fbd74b1e654b5ee633ae2770fd77eb90796341527d9eff517d41c34b64eef

Verify integrity before mounting into the VM:
  sha256sum printer_driver_v4.7.0_for_win.zip

Inside the Windows VM (http://127.0.0.1:8006), drivers are mounted read-only at:
  \\host.lan\Data\drivers
