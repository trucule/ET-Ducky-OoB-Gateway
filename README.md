# ET Ducky Gateway

## Raspberry Pi Deployment Guide

---

## Overview

The ET Ducky Gateway is a lightweight Linux service that runs on a Raspberry Pi and provides out-of-band management for hardware on your local network. It connects to the ET Ducky cloud over a persistent WebSocket, scans the local network for AMT and DASH-capable devices, and relays power control and inventory commands from the dashboard to target hardware.

This guide walks you through taking a Raspberry Pi from a fresh OS image to a fully connected and operational gateway.

---

## Requirements

### Hardware

* Raspberry Pi 4 or newer (64-bit OS required)
* MicroSD card (8GB or larger)
* Wired Ethernet connection (recommended over Wi-Fi)

### Network

* Outbound internet access on TCP 443 to `etducky.com`
* Same subnet as the hardware you want to discover

### Software

* Raspberry Pi OS Lite (64-bit)
* .NET 8 runtime (installed automatically by the package)

---

## Setup Instructions

### 1. Image the Raspberry Pi

Use Raspberry Pi Imager (required — do not skip advanced configuration).

Download: https://rptl.io/imager

Configure the image:

* OS: **Raspberry Pi OS Lite (64-bit)**
* Select your SD card
* Open Advanced Options (`Ctrl + Shift + X`)

Set:

* Hostname: `etducky-gateway-pi`
* Enable SSH (password authentication)
* Username: `etducky` (or your preference)
* Password: *(set a strong password)*
* Wi-Fi: configure only if not using Ethernet
* Locale: timezone and keyboard layout

Write the image, insert the SD card, and power on the Pi. Wait ~60 seconds for first boot.

Connect:

```
ping etducky-gateway-pi.local
ssh etducky@etducky-gateway-pi.local
```

---

### 2. Build and Package the Gateway (Windows)

From the repository root (requires .NET SDK):

Publish the binary:

```
.\ETDucky.Gateway\packaging\publish-gateway.ps1 `
  -Runtime linux-arm64 -Configuration Release `
  -Output .\ETDucky.Gateway\artifacts\gateway-linux-arm64
```

Create the deployment package:

```
tar -czf .\ETDucky.Gateway\artifacts\ETDucky.Gateway.tar.gz `
  -C .\ETDucky.Gateway\artifacts\gateway-linux-arm64 .
```

---

### 3. Copy Files to the Pi

Transfer the package and install scripts:

```
scp .\ETDucky.Gateway\artifacts\ETDucky.Gateway.tar.gz etducky@etducky-gateway-pi.local:/home/etducky/
scp .\ETDucky.Gateway\install\setup.sh etducky@etducky-gateway-pi.local:/home/etducky/
scp .\ETDucky.Gateway\install\update.sh etducky@etducky-gateway-pi.local:/home/etducky/
scp .\ETDucky.Gateway\install\etducky-gateway.service etducky@etducky-gateway-pi.local:/home/etducky/
```

---

### 4. Install the Gateway on the Pi

Fix Windows line endings (required):

```
sed -i 's/\r//' setup.sh update.sh
```

Make scripts executable and run setup:

```
chmod +x setup.sh update.sh
./setup.sh
```

Deploy the gateway package:

```
./update.sh /home/etducky/ETDucky.Gateway.tar.gz
```

Note: The update script automatically stops the service, installs the new version, fixes permissions, and restarts the service.

---

### 5. Provision a Gateway Token

1. Log into the ET Ducky dashboard
2. Navigate to **Agents → Install New Agent**
3. Click **Create Token**
4. Select **Gateway** (not Windows Agent)
5. Enter a name (e.g. `Site A - Pi Gateway`)
6. Copy the generated token (`etd_gateway_...`)

IMPORTANT: The token is shown only once and is never stored server-side. Store it securely.

---

### 6. Configure the Gateway

Edit the configuration file:

```
sudo nano /opt/etducky-gateway/appsettings.json
```

Update with your token:

```
{
  "Gateway": {
    "AgentToken": "etd_gateway_YOUR_TOKEN_HERE",
    "CloudApiUrl": "https://etducky.com",
    "CloudWsUrl": "wss://etducky.com/api/ws/gateway",
    "ScanSubnets": [ "auto" ],
    "ScanIntervalMinutes": 15,
    "GatewayClusterId": "etducky-gateway-pi"
  }
}
```

---

### 7. Start and Verify

Start the service:

```
sudo systemctl start etducky-gateway.service
```

View logs:

```
journalctl -u etducky-gateway.service -f
```

Expected healthy output:

```
[INF] Discovery service started. Interval=15m
[INF] Heartbeat service started. Interval=30s
[INF] Local UI started on http://+:8080/
[INF] Connected to gateway cloud socket
[INF] Starting discovery scan. Reason=startup
[INF] Discovery ping alive hosts: N
[INF] Discovery scan completed. Reason=startup, Found=N, DurationMs=XXXX
```

Verify auto-start:

```
systemctl is-enabled etducky-gateway.service
```

Expected result:

```
enabled
```

---

### 8. Updating the Gateway

To deploy a new version:

```
scp .\ETDucky.Gateway\artifacts\ETDucky.Gateway.tar.gz etducky@etducky-gateway-pi.local:/home/etducky/
ssh etducky@etducky-gateway-pi.local
./update.sh /home/etducky/ETDucky.Gateway.tar.gz
```

---

## Troubleshooting

| Symptom                                        | Fix                                                            |
| ---------------------------------------------- | -------------------------------------------------------------- |
| bash: ./setup.sh: /bin/bash^M: bad interpreter | Run `sed -i 's/\r//' setup.sh update.sh`                       |
| Permission denied on binary                    | `sudo chmod +x /opt/etducky-gateway/ETDucky.Gateway`           |
| WebSocket returns 401                          | Ensure token starts with `etd_gateway_` and is a Gateway token |
| Lease owned by another gateway                 | Wait ~30 seconds and retry                                     |
| Discovery scan completed, Found=0              | No AMT/DASH devices or OOB disabled in BIOS                    |
| Gateway shows as Desktop Agent                 | Hard refresh browser (`Ctrl+Shift+R`)                          |

---

## Completion

The gateway is now fully operational. It will:

* Automatically reconnect after reboots
* Handle network interruptions gracefully
* Continuously scan and report discovered devices
