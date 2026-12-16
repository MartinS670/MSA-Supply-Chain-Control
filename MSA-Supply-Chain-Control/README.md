# MSA Supply Chain Control

Set up your own supply chain in Cities: Skylines II. Choose where your businesses buy and sell goods, and how your cargo terminals and warehouses replenish their stock.

- Set trade rules for individual buildings or entire districts.
- Set stock thresholds and order limits for cargo terminals and warehouses.
- Inspect transport bookings and clear eligible pending bookings while the game is paused.
- Export policies for backup and review them before importing.

This repository contains the source for **1.0.78 Public Beta**, built for **Cities: Skylines II 1.7.0f1**. Players can install **MSA Supply Chain Control (Beta)** from [Paradox Mods](https://mods.paradoxplaza.com/games/cities_skylines_2).

## Build from source

Install the **.NET 8 SDK**. Use the `Cities2_Data/Managed` directory from your own copy of Cities: Skylines II. Open PowerShell in the repository root and adjust the example path to your installation.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1 -Cs2Managed "C:\Games\Cities Skylines II\Cities2_Data\Managed"
```

The script builds both Release assemblies and places the two DLLs, the UI module and the manifest in `artifacts/Content`. The JavaScript module ships as source and requires no separate build step.

| Path | Contents |
| --- | --- |
| `src/Cargo3Briar` | Trade rules, stock planning and compatibility with the game's freight systems |
| `src/MSAStockTools` | Inventory editing, booking inspection and queue operations |
| `ui/Cargo3.mjs` | In-game menus and building panels |
| `mod.json` | Mod manifest |

## Paradox build reference

These are the SHA-256 hashes of the files shipped in the 1.0.78 Public Beta. Local builds can produce different DLL hashes because the compiler embeds build paths.

| File | SHA-256 |
| --- | --- |
| `Cargo3Briar.dll` | `68dd5098de29e713b223ce57b0cd2534c0f369ead53858af37721eeb911086d2` |
| `MSAStockTools.dll` | `70265b28e7eb25f9d6a0da6e2c499125b29f23f9e8730fa0743e04bc68f3a126` |
| `Cargo3.mjs` | `92b13056d279a66cdea5d1388695dd14ebcd9bf65c67ccc1d7fb1ee83c7e2f06` |
| `mod.json` | `fb05b3c50194d2427df9120d23d427d4d60c572fdeef5348e3c028388431c25c` |
