# ClearTunnel 2.3

[Tiếng Việt](README.vi.md) | **English**

A local HTTP/HTTPS/SOCKS5 proxy for Windows that helps you reach sites blocked by deep packet inspection (DPI). It splits the first TLS ClientHello into pieces (TCP segments and TLS records) **without altering its content**, resolves names over encrypted DNS (DoH), and in *Auto* mode learns per site which method works. Pure C# 5 / .NET Framework 4.8, no dependencies, built with the compiler that ships with Windows.

Ideas are inspired by [GreenTunnel](https://github.com/sadeghhayeri/greentunnel) and [PowerTunnel](https://github.com/krlvm/powertunnel); the code is written from scratch.

## Download
Get `ClearTunnel-<version>-win.zip` from **[Releases](../../releases/latest)** (Windows 10/11, nothing else to install).

1. Unzip and run `ClearTunnel.exe`. It turns protection on and points the Windows proxy to `127.0.0.1:8881`.
2. Check the download against `SHA256SUMS.txt` from the same release:
   ```powershell
   Get-FileHash .\ClearTunnel-2.3.0-win.zip -Algorithm SHA256
   ```
3. The exe is **not code-signed**, so Windows SmartScreen may warn. Check the hash, or build it yourself (see below).
4. To uninstall, quit from the tray icon (the Windows proxy is restored), then delete the folder. Settings stay in `%APPDATA%\ClearTunnel\`.

If the app is killed (Task Manager, crash), a small watchdog process (also named `ClearTunnel.exe`) restores the Windows proxy. If you still lose connectivity, run `ClearTunnel.exe --reset-proxy`.

## Command line
| Option | Effect |
|---|---|
| `--headless` | No window (Ctrl+C to stop) |
| `--port 9000` | Use another port |
| `--no-sys-proxy` | Do not touch the Windows proxy. With `--headless`, can run next to the normal instance |
| `--minimized` | Start in the tray |
| `--mode 0..8` | Bypass mode for this run only |
| `--lang vi\|en` | Interface language for this run only |
| `--probe` | Try each mode on sample sites and print a table |
| `--dns-bench` | Measure the DoH servers |
| `--verbose` | Detailed log |
| `--reset-proxy` | Turn the Windows proxy off and exit |

## Bypass modes
| Mode | What it does |
|---|---|
| **Auto** (default) | Per site: try direct first; if no ServerHello arrives, try splitting (TCP-only splits are preferred over TLS record splits, which some anti-DDoS frontends mishandle), then remember what worked for 24 hours (cleared when the network changes) |
| Split TLS record | ClientHello as 2 TLS records in 3 TCP packets |
| Split SNI | TCP cuts at the first byte, before the SNI and inside it |
| Many small chunks | The start of the hello, up to the SNI, in N-byte pieces |
| Deep split | 5 small TLS records, one per packet, SNI cut in two |
| Split first byte | 1 byte, then the rest |
| Disorder (experimental) | First piece sent with TTL 1 so it arrives last |
| Urgent byte (experimental) | An out-of-band byte inside the domain name |
| Off | Encrypted DNS only |

Only the first packet of each connection is split; the rest is relayed directly, so speed is barely affected. Splitting applies to ports 443 and 8443. The proxy never edits the ClientHello (no padding, no SNI case changes): that would break the TLS Finished hash.

**Limits:** no raw-packet tricks (fake packets, low TTL) since that needs a driver; no QUIC/UDP; some ISPs may block in ways this cannot bypass.

## SOCKS5
Same port as HTTP (`127.0.0.1:8881`). CONNECT only, IPv4 / IPv6 / domain names; no UDP ASSOCIATE or BIND. Prefer remote DNS (`socks5h`).

## Security
- Listens on `127.0.0.1` only by default. LAN mode requires a username and a password of 8+ characters (stored with Windows DPAPI), can block private network targets, and slows down password guessing.
- HTTPS is never decrypted (no MITM, no certificate installed).
- Request smuggling checks, 32 KB header limit, idle and half-closed connection timeouts, 2048 connection cap.
- No independent security audit has been done.

## Build and test
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
```powershell
powershell -ExecutionPolicy Bypass -File tests\run.ps1
```
The output is `bin\ClearTunnel.exe`. Tests run offline and do not touch the Windows proxy; add `-Soak` for a load test of about 5 minutes.

**Contributing:** C# 5 syntax only. UI strings are written in Vietnamese inside `L.T("...")`; add the English text to `src/Strings.cs` (the tests fail if one is missing).

## License and notice
MIT (see `LICENSE`). Provided as is, without warranty. Use it only where it is legal and only for content you are allowed to access. The app sends your data nowhere except the destination server and the DoH server you choose.
