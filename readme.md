<img src="pictures/Remote-Gamehub.ico" width="128" alt="icon">

# Remote-Gamehub

A server speaks the NVIDIA Shield protocol (GameStream) and streams a Windows game host to its clients. Fully compatible with the stock
[Moonlight clients](https://app.lizardbyte.dev/Sunshine/#Clients).

[![Downloads](https://img.shields.io/github/downloads/andrey-lysikov/Remote-Gamehub/total)](https://github.com/andrey-lysikov/Remote-Gamehub/releases/latest)
[![Release](https://img.shields.io/github/v/release/andrey-lysikov/Remote-Gamehub)](https://github.com/andrey-lysikov/Remote-Gamehub/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2011%20x64-blue)](https://github.com/andrey-lysikov/Remote-Gamehub/releases/latest)

## Features

- Desktop and game streaming to any Moonlight client, up to 4K
- Encoding on the graphics card: NVIDIA and AMD (H.264, HEVC and AV1) in 4:2:0 or 4:4:4
- High dynamic range when the screen supports it
- Gamepad support, through [ViGEmBus](https://github.com/nefarius/ViGEmBus)
- Games found automatically in the launchers — Steam, Xbox and Game Pass, Epic, GOG, EA, Battle.net — and in folders of your own
- Allow create app starters for application without stream (like console or llm)
- Cover art fetched automatically for the games found, from the store catalogue
- Automatic discovery, so a client finds this machine without being given an address
- Optional UPnP forwarding of the streaming ports, for playing over the internet (and anti-ddos system for this)
- Full 5.1 and 7.1 surround sound support
- Virtual mouse, if you don't have a HID device connected
- Virtual display support (you need to install the driver yourself)

*WARNING: the application is not signed, so Windows will ask you to allow it to run.*

## Screenshots

<p align="center">
  <img src="pictures/status.jpg" height="600">
</p>

## Pairing

You need to open the status page in a browser (example: http://localhost or http://hostname), and on the page you give the device a
name, type the digits and press Save.

## Settings

The settings live in `Remote-Gamehub.conf`:

### [General]

| Setting | Default | Description |
|---|---|---|
| `Debug` | `false` | Write every step to the log, not only warnings and errors. |
| `HostName` | `auto` | The name Moonlight shows for this machine. `auto` uses the computer name. |
| `VirtualDisplay` | `false` | Prefer a virtual display driver over a real screen, when one is found. The server never installs one itself; the installer's own checkbox does, if you asked it to. |
| `Output` | `auto` | Which screen to stream: `auto` for the one attached to the desktop, a screen's own number (shown in the log at startup) or a piece of its name for another. |

### [Network]

| Setting | Default | Description |
|---|---|---|
| `PortBase` | `47989` | First port of the block Moonlight expects (1024–65000). Every other port is derived from it. |
| `BindAddress` | `any` | Address to listen on. `any` accepts connections on every interface. |
| `WebPort` | `80` | Port of the status and pairing page. Local network only. |
| `Upnp` | `false` | Ask the router, over UPnP, to forward the streaming ports from the internet. |
| `Firewall` | `true` | Add rules to Windows Firewall at every start that let clients reach the ports above, on private and domain networks. `false` leaves the firewall to you. |
| `BlockAfterFailures` | `5` | While the ports are forwarded, an address outside this network that fails to pair this many times (0–100) is refused for `BlockMinutes`. |
| `BlockMinutes` | `15` | How long such an address is refused, in minutes (1–1440). |

### [Games]

| Setting | Default | Description |
|---|---|---|
| `Steam` | `true` | Look for installed games in Steam. |
| `Xbox` | `true` | Look for installed games in Xbox and Game Pass. |
| `Epic` | `false` | Look for installed games in Epic Games. |
| `Gog` | `false` | Look for installed games in GOG. |
| `Ea` | `false` | Look for installed games in EA app. |
| `BattleNet` | `true` | Look for installed games in Battle.net. |
| `Folders` | *(empty)* | Folders of your own, separated by commas; a name with a comma goes in quotes or brackets: `D:\Games, "E:\Discs, old", [F:\Emulators (2004)]` |
| `Depth` | `2` | How many folder levels below each of those to look into (1–8). 1 is the folder itself. |

## Tech

- Written in C#, for Windows 11 or newer
- Needs the [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/11.0) on the host
- A discrete NVIDIA or AMD card only.
- Based on [LizardByte Sunshine](https://app.lizardbyte.dev/Sunshine/)
