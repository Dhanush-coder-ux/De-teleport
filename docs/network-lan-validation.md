# RemoteX Milestone 3 — Physical LAN Validation & Firewall Guide

## 1. Local Machine Network & Firewall Audit (Observed)
- **Physical LAN Interface:** `Wi-Fi` (`10.211.165.101/24`)
- **Virtual Interface Excluded by `LanNetworkDiscovery`:** `vEthernet (WSL (Hyper-V firewall))` (`172.27.128.1/20`)
- **Active Network Profile:** `Dhanush 479` (`Wi-Fi`) — currently set to **`Public`**
- **Windows Defender Firewall Profiles:** `Domain`, `Private`, and `Public` are all **`Enabled = True`** with `DefaultInboundAction = NotConfigured` (which blocks unsolicited inbound connections by default).
- **Existing `RemoteX` Firewall Rules:** None installed by default.

---

## 2. Required Windows Firewall Configuration (Host & Viewer PCs)

Because Windows Firewall blocks unsolicited inbound TCP and UDP traffic (especially on `Public` Wi-Fi profiles):

1. **Recommended:** Switch your trusted home/lab Wi-Fi or Ethernet profile to **Private** on both PCs (Windows Settings → Network & internet → Properties → Private network), or run as Administrator:
   ```powershell
   # Optional: set Wi-Fi profile to Private if on a trusted LAN
   Set-NetConnectionProfile -InterfaceAlias "Wi-Fi" -NetworkCategory Private

   # Add inbound rules for TCP 47920 (TLS signaling) and UDP WebRTC media
   ./scripts/configure-lan-firewall.ps1 -Apply -Port 47920
   ```
2. **If testing via `dotnet run` instead of `RemoteX.Desktop.exe`:** Windows Firewall prompts for `dotnet.exe` (or add a rule for `C:\Users\<User>\.dotnet\dotnet.exe` on `Private` profile), because `dotnet run` hosts `RemoteX.Desktop.dll` inside `dotnet.exe`.
3. **If you must remain on a `Public` Wi-Fi profile:** Either explicitly allow `Public` in the firewall rule (`-Profile Private,Domain,Public` only in controlled lab networks) or expect Windows to block direct inbound connections.

---

## 3. Security & TLS Trust Between Two Computers
- **No Weakened Security:** TLS 1.2/1.3 (`SslStream`), single-use pairing code verification (`CryptographicOperations.FixedTimeEquals`), Target Device ID verification, explicit host consent (`IncomingRequestOverlay`), and per-session 256-bit `SessionAuthToken` are all strictly enforced.
- **TLS Certificate Configuration:**
  - When **Toggle LAN Host** is enabled, `AuthenticatedLanSignalingServer` generates an ephemeral ECDSA P-256 certificate with Subject Alternative Names (`127.0.0.1`, local hostname, and discovered physical LAN IPv4 addresses) and displays its **SHA-256 Fingerprint** on the Home dashboard.
  - On the Viewer PC, paste that **TLS SHA-256 Fingerprint** into **Connect → Host TLS SHA-256 Fingerprint** to pin and verify the Host's exact certificate against LAN MITM attacks.

---

## 4. Two-Computer Physical LAN Test Procedure

### On Computer A (Host)
1. Ensure firewall rules are configured (`./scripts/configure-lan-firewall.ps1 -Apply -Port 47920`).
2. Launch RemoteX (`dotnet run --project apps/desktop/RemoteX.Desktop/RemoteX.Desktop.csproj`).
3. On **Home**, click **Toggle LAN Host**. Verify it displays your physical LAN IP (e.g. `10.211.165.101:47920 (TLS)`) and **TLS SHA-256** fingerprint.
4. Share **My Device ID**, **Temporary Single-Use Access Code**, **LAN Endpoint**, and **TLS SHA-256 Fingerprint** with Computer B.

### On Computer B (Viewer)
1. Launch RemoteX.
2. Open **Connect** (or enter ID on Home and click Connect).
3. Enter Computer A's **Remote Device ID**, **Temporary Access Code**, **Direct LAN Endpoint** (e.g. `10.211.165.101:47920`), and **Host TLS SHA-256 Fingerprint**.
4. Click **Connect Now**.

### Approval & Streaming Verification
1. Computer A displays the **Incoming Remote Session Request** modal with Computer B's Device ID, OS, and countdown timer.
2. Click **Accept & Start Session** on Computer A.
3. Both PCs enter **SessionViewer** and automatically start WebRTC DTLS-SRTP streaming (`WGC + Media Foundation H.264`).
4. Verify live video on Computer B and record observed metrics (`Resolution`, `Actual FPS`, `Bitrate`, `Packet Loss`, `RTT`, `End-to-End Latency`).
5. Click **Disconnect** on either PC, verify both return cleanly to `Online`, and verify a **Reconnect** attempt succeeds using a fresh single-use pairing code.

---

## 5. Known NAT & Firewall Limitations
- **AP / Client Isolation:** Many corporate, campus, or guest Wi-Fi access points enable *Client Isolation*, dropping direct device-to-device TCP/UDP packets on the same subnet; those networks require a `coturn` TURN relay (configured in Settings → Network & WebRTC, full backend provisioning in Milestone 6).
- **Asymmetric Firewalls / Symmetric NAT:** Across separate subnets or strict NATs, direct `host` ICE candidates fail without STUN/TURN relay (`coturn`).
- **Ephemeral High UDP Ports:** SIPSorcery binds random ephemeral UDP ports for ICE/RTP; firewall rules must permit the application executable (`RemoteX.Desktop.exe` / `dotnet.exe`) rather than a single static UDP port.
