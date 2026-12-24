# PixelWorldsServer2 — server Pixel Worlds v103 (.NET 10)

Server ini **memakai seluruh implementasi v103 dari [`example/fix-critical=login`](example/fix-critical=login)**
(folder `Protocol/`, `Server/`, `DataAccess/`, plus `Data/` dan `appsettings.json`), yaitu sumber yang
sama dengan build yang sudah terbukti jalan di client v103. Satu-satunya yang dibuang dari source itu
adalah **kode auto login**: server tidak menulis Cognito identity ke registry client dan tidak memaksa
client masuk ke akun tertentu (lihat [`docs/SETUP-WINDOWS.md`](docs/SETUP-WINDOWS.md) §8.2).

Yang ditambahkan repo ini di atas source tersebut: skrip `scripts\build|run|test`, berkas
konfigurasi (`config.txt`, `appsettings.json`), dokumentasi, dan test suite yang berjalan lewat TCP
sungguhan (`tests/`).

> **Panduan Windows langkah demi langkah:** [`docs/SETUP-WINDOWS.md`](docs/SETUP-WINDOWS.md)
> **Status & laporan akhir:** [`docs/FINAL-REPORT.md`](docs/FINAL-REPORT.md)
> **Daftar perubahan / akar masalah:** [`docs/MIGRATION-v103.md`](docs/MIGRATION-v103.md)

## Requirement

- .NET 10 SDK (Windows: <https://dotnet.microsoft.com/download/dotnet/10.0>)
- Folder `Data\` di samping executable (disalin otomatis oleh build): `blocks-config.csv`,
  `default-blocks-config.csv`, `wearable-animation-storage.json`, `PIXELSTATION.bin`,
  `tutorial-world.bin`

## Build & run

**Windows:**

```bat
scripts\build.bat     rem restore + Release build, warning = error
scripts\run.bat       rem pakai config.txt (default port 10001)
scripts\test.bat      rem test suite (TCP + BSON sungguhan)
```

**Linux / macOS:**

```bash
./scripts/build.sh
./scripts/run.sh
./scripts/test.sh
```

`config.txt` — server v103 hanya membaca port:

```ini
port|10001
```

`PixelWorldsServer2/appsettings.json` — lokasi data:

```json
{ "Database": { "DataPath": "SaveData" } }
```

Pemain dan world disimpan sebagai JSON (`SaveData\Players\*.json`, `SaveData\Worlds\*.json`). Log
ada di `logs\logfile.txt` di samping executable (diatur `log4net.config`).

Kalau port sudah dipakai, server berhenti dengan pesan jelas:
`Cannot start server: port 10001 is already in use.` — tidak pernah "terlihat jalan" tanpa listener.

`stop` di admin console / `Ctrl+C` menjalankan shutdown berurutan: stop listener → selesaikan event
yang masih jalan → simpan semua pemain & world → exit.

## Admin console

Konsol aktif di jendela server:

```
help / ?                          daftar perintah
list / players                    pemain online
worlds                            world yang dimuat
getinfo <nama|id>                 detail pemain
givegems <nama|id> <n>            tambah/kurangi gems
setgems <nama|id> <n>             set gems
setrank <nama|id> <none|moderator|admin|influencer>
setadmin / setmod / setvip        singkatan rank
save                              simpan semua
stop / shutdown                   simpan lalu berhenti
```

## Fitur (mengikuti implementasi v103)

- Login v103 lewat `GPd` (token flow: `LoginTokenUpdate` → token 24 karakter), akun baru otomatis
  `SUBJECT_XXXXXXX`
- World: `PIXELSTATION` (dari `Data/PIXELSTATION.bin`) + `TUTORIAL1..TUTORIAL12`, world lain
  di-generate dan disimpan sebagai JSON
- Paket world lengkap sesuai `GetWorldResponse` v103 (`WorldSizeSettingsType`, empat layer, hit
  buffer, collectables, planted seeds, world items)
- Set/break block (foreground, background, air), collect, seed & harvest, wearable/weapon, chat
  world, status icon, kamera zoom, rename pemain, menu world info, sync time, ping
- Per-pemain event queue: paket satu pemain diproses berurutan, pemain lain tidak saling tunggu
- Framing TCP `[int32 panjang][BSON]` dengan batas ukuran paket dan validasi `mc`
- Penyimpanan JSON per pemain/world + log rolling

## Tidak termasuk

- Kode auto login (penulisan Cognito identity ke registry) — lihat §8.2 di panduan
- Command chat admin di dalam game (`/give`, `/item`, …) — administrasi lewat admin console
- Embedded Discord bot & `MusicIndex`/`WorldItems` khusus: source v103 tidak memakainya
