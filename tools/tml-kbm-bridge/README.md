# tml-kbm-bridge (Linux WiFi KBM Client)

Ultra-low-latency native Linux UDP keyboard and mouse sender for `tModLoader iOS` (protocol `TMLKBM v1`, UDP port `27410`).

## Build

```bash
cd tools/tml-kbm-bridge
cargo build --release
ln -sf "$(pwd)/target/release/tml-kbm-bridge" ~/.local/bin/tml-kbm-bridge
```

## Run

Auto-discover your iPad on WiFi:

```bash
tml-kbm-bridge
```

Or connect directly to the IP shown on the iPad probe HUD (`[KBM] UDP <ip>:27410`):

```bash
tml-kbm-bridge --host 192.168.1.42
```

### Options

- `--host <ip>` — iPad IPv4 address (skips broadcast discovery)
- `--port <port>` — UDP port (default: `27410`)
- `--sens <float>` — Mouse sensitivity multiplier (default: `1.0`)
- `--rate <hz>` — Max mouse frame rate in Hz (`60..1000`, default: `1000`)
- `--list` — Discover iPads on LAN and exit

## Controls

- **Click inside window** — Capture cursor and send raw KBM input to the iPad
- **`Alt + Tab`** (or **`Right Ctrl + Right Shift`**) — Release all keys/buttons on the iPad and exit game focus
- **`Alt + ArrowUp` / `Alt + ArrowDown`** — Increase / decrease mouse sensitivity live
