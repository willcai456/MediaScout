# PanSou (bundled)

Source: https://github.com/fish2018/pansou, commit 221665fb2c9279f22af4684ea2d8c0c331eac1cc (2026-10-12), MIT licence.
FireFly.app ships it as `Contents/Resources/server/pansou` and FireFly starts it on 127.0.0.1 to find Quark share links.

Local change: `main.go` listens on `BIND_ADDR + ":" + PORT`; FireFly sets `BIND_ADDR=127.0.0.1` so PanSou is not reachable from the network.

Build (done by scripts/build-mac-app.sh): needs Go; PanSou's sonic dependency does not compile on Go 1.27, so the script pins `GOTOOLCHAIN=go1.25.5`.
