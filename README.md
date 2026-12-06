<p align="center">
  <img src="docs/logo.svg" width="64" alt="Rackline">
</p>

<h1 align="center">Rackline</h1>

<p align="center">
  <b>Every client's servers, switches and routers in one window.</b><br>
  A Windows app for MSPs and network admins.
</p>

<p align="center">
  <a href="https://github.com/gekomod/Rackline/releases/latest"><img src="https://img.shields.io/github/v/release/gekomod/Rackline?color=4f46e5" alt="Release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-4f46e5" alt="Windows">
  <img src="https://img.shields.io/badge/license-MIT-12b76a" alt="MIT">
</p>

<p align="center">
  🇬🇧 English · <a href="README.pl.md">🇵🇱 Polski</a>
</p>

<p align="center">
  <img src="docs/screenshots/overview.png" alt="Rackline overview" width="900">
</p>

## Download

| Package | Size |
| --- | --- |
| [**Rackline-Setup-3.2.0-x64.msi**](https://github.com/gekomod/Rackline/releases/latest) — Windows installer | 86 MB |
| `winget install Rackline.Console` | — |
| [Rackline-Server-3.2.0.zip](https://github.com/gekomod/Rackline/releases/latest) — team server (Windows Server / Docker) | 142 MB |

## Features

- **Real-time monitoring** — SNMP v2c/v3, ICMP, WMI and SSH; CPU, memory, temperature, port traffic and PoE every 60 s.
- **Tabbed SSH / Telnet console** — per-vendor command snippets, broadcast to many sessions, session recording.
- **Automatic config backups** — daily running-config backups, change detection, line-by-line diff, one-click restore.
- **Port configuration** — state, description, VLANs (access/trunk), PoE and speed for MikroTik, Allied Telesis and Cisco, with a change summary before applying.
- **Linux updates over SSH** — list of pending apt / dnf / yum packages with security fixes marked, upgrade all or selected packages, reboot when required.
- **MikroTik firewall, DHCP and WireGuard** — filter and NAT rules with counters, port forwarding, static DHCP leases, WireGuard clients with keys and a ready client config.
- **MikroTik routing, queues and diagnostics** — static routes with OSPF/BGP neighbour status, simple queues (bandwidth limits), ping, traceroute and Torch run from the router.
- **MikroTik scripts, CAPsMAN and containers** — router scripts with an editor and the scheduler, CAPsMAN access points, radios and Wi-Fi clients, RouterOS containers (start / stop, autostart, add from an image).
- **Server firmware (Dell, HPE)** — component versions compared with the Dell catalog and the HPE repository, verified package download and install through Redfish (iDRAC8/9, iLO 6), own package upload.
- **Network topology** — discovered from LLDP/CDP at layer 2 and 3.
- **Alerts and on-call** — thresholds, maintenance windows, Teams / e-mail / SMS.
- **Multi-client** — separate client environments, roles, credential vault, Microsoft Entra ID sign-in.
- **English and Polish interface** — follows the Windows language or the choice in Settings → General.

## Supported vendors

Cisco (IOS, IOS-XE, NX-OS) · MikroTik RouterOS · HPE/Aruba (ArubaOS-Switch, AOS-CX) · Juniper Junos · Ubiquiti UniFi · Dell iDRAC · HPE iLO · Windows Server · Linux · Proxmox VE · VMware ESXi · Hyper-V · Synology · QNAP · UPS (APC, UPS-MIB)

## Screenshots

| Overview | Devices |
| --- | --- |
| ![](docs/screenshots/overview.png) | ![](docs/screenshots/devices.png) |
| **Console** | **Config backups** |
| ![](docs/screenshots/console.png) | ![](docs/screenshots/backups.png) |

## System requirements

| | |
| --- | --- |
| OS | Windows 10 22H2 or Windows 11, 64-bit |
| CPU | 2 cores, x64 |
| Memory | 500 MB |
| Disk | 500 MB |
| Runtime | .NET 8 Desktop Runtime (bundled) |
| Network | UDP 161/162, 514 · TCP 22, 443 |

## Pricing

| Community | MSP | Enterprise |
| --- | --- | --- |
| **Free** · up to 50 devices, 1 user, MIT | **$1 / device / mo** · unlimited clients, 25 users | **Custom** · HA server, audit, 24/7 SLA |

## FAQ

<details><summary>Is Rackline open source?</summary>
Yes, the code is MIT-licensed. The Customer plan needs no key (50 devices, 1 user); Pro and Master are an offline license key (Settings → License) that lifts the limits and adds reports, templates and support.
</details>
<details><summary>Where are device passwords stored?</summary>
In an AES-256 encrypted vault on your PC or your own server. Credentials never leave your infrastructure.
</details>
<details><summary>Do I need a server?</summary>
No. The app alone is enough when working solo; the team server is for shared clients, alerts and backups.
</details>

## Changelog

**3.2.0** — 2026-11-28
- New: config version diff and restore
- New: Juniper Junos module via NETCONF
- Fix: SSH reconnect after PC sleep

[All releases →](https://github.com/gekomod/Rackline/releases)

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE) © 2026 Rackline
