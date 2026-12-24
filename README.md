# PixelWorldsServer2

First ever Pixel Worlds Private Server (Can be validated by the date this repo was created),
[Also this is the second version of PWPS, refer to github.com/playingoDEERUX/PixelWorldsServer for V1 which was released way earlier and has less features than this]

> **Client version:** server menjawab `VChk` dengan `VN = 103` (default `gameversion` di
> `config.txt`), sama dengan repo referensi `example/Pixel-Worlds-Server-main`. Login dengan
> Cognito maupun dengan token server (`LoginTokenUpdate`, gaya client di folder `example/`)
> dua-duanya didukung. Panduan Windows: [`docs/SETUP-WINDOWS.md`](docs/SETUP-WINDOWS.md).
>
> **Client PC & "Critical login error...":** client v103 PC berhenti sebelum mengirim `GPd` bila
> Cognito identity di registry-nya kosong. Server mengisi identity lokal saat start (Windows, hanya
> bila kosong) dan ada `scripts\fix-client-login.bat` untuk manual — lihat
> [`docs/SETUP-WINDOWS.md`](docs/SETUP-WINDOWS.md) §8.2.
>
> **Status migrasi (.NET 10 / client v103):** Release build **hijau (0 warning, 0 error)** dan
> test suite **39/39 lulus** (Windows 10/11 + .NET 10 SDK). Yang belum: uji in-game dengan client
> v103. Baca [`docs/FINAL-REPORT.md`](docs/FINAL-REPORT.md) untuk status per persyaratan
> (PASS / FAIL / NOT IMPLEMENTED / NOT TESTED / BLOCKED) dan
> [`docs/MIGRATION-v103.md`](docs/MIGRATION-v103.md) untuk daftar perubahan + akar masalah setiap bug.

## Requirement

- .NET 10 SDK
- `player.dat`, `items.txt` di samping executable (atau di folder `--root`)
- Folder `maps/` (dibuat otomatis; world disimpan sebagai `.map`)

## Build & run

**Windows** (lihat tutorial lengkap di [`docs/SETUP-WINDOWS.md`](docs/SETUP-WINDOWS.md)):

```bat
scripts\build.bat
scripts\run.bat
scripts\run.bat --port 10002
scripts\test.bat
```

**Linux / macOS:**

```bash
./scripts/build.sh                  # restore + Release build, warning = error
./scripts/run.sh                    # pakai config.txt (default port 10001)
./scripts/run.sh --port 10002       # override port
./scripts/run.sh --root /data/pw    # lokasi database/items/player.dat/maps
./scripts/test.sh                   # 37 test (parser, protokol, admin console)
./scripts/test.sh Pay               # filter nama test
```

`config.txt` (lihat `config.example.txt`):

```ini
port=10001
gameversion=103
maxplayers=200
autosave_seconds=60
max_queued_events=256
enable_discord_bot=false
discord_token=
enable_beta_message=true
```

Kalau port sudah dipakai, server mencetak error yang jelas dan keluar dengan **exit code 1**
(tidak pernah "terlihat jalan" tanpa listener).

`Ctrl+C` / `SIGTERM` / `stop` di console menjalankan shutdown berurutan: stop listener → stop game
loop → selesaikan event → simpan player & world → tutup DB → exit.

## Admin console

Ketik di terminal server: `help`, `list`, `getinfo <nama|id>`, `givegems <nama> <jumlah>`,
`setgems <nama> <jumlah>`, `setrank <nama> <player|moderator|influencer|admin>`, `worlds`,
`save`, `stop`.

## Command chat player

`/help`, `/item <id>`, `/find <kata...>`, `/register <nama> <pass>`, `/login <nama> <pass>`,
`/gm <pesan>` (100 gems), `/spin`, `/pay <nama> <jumlah>` (50–9.999.999), `/clearinv`.

`/seed` **tidak diimplementasikan** — tidak ada implementasi yang bisa diverifikasi di repo asli
maupun di kedua repo referensi (lihat `docs/FINAL-REPORT.md` §3).

## Features

- Multiplayer
- Breaking/Placing Blocks/Water/Gates + Damaging them
- Registration System
- Chatting
- Wearing Clothes
- Collecting/Collectables & Dropped items
- Worlds
- Broadcasting Global Message
- Saving/Loading players/worlds from SQLite & file (You will need 'maps' folder in location of server executable, world files are saved as .map)
- NOTE: The Player & World session managers keeps players in memory before flushing them to DB, even if a player goes offline - it takes some time for a player session to be unloaded.
- Shop working with almost all packs
- Basic Lock System with ownership
- Proper Ticking System and message handling just like in real PW so that the PW Client never dies or gets disconnected randomly
- Getting free items via /give and /find
- Proper TCP Server with Timeout Handling (within my own FeatherNet TCP wrapper)
- Easy management
- Respawning to Spawn Entrance
- Multithreading: per-player event queues (one sequential queue per player, players independent), packet sending and sessions are thread-safe
- Proper Admin Console (see above)
- Logger Thread
- Integrated/Embedded Discord Bot
- Proper Session Management
- Proper message framing to handle packets beyond 64KB if ever needed (within my own FeatherNet TCP wrapper)
- Many more

Fast & Reliable Code: Uses SQLite as backend for Database Management (Microsoft.Data.Sqlite, so it
runs on .NET 10 on Windows & Linux without native SQLite builds).
