# Tutorial setup di Windows — Pixel Worlds Server (protocol v103, .NET 10)

Server ini adalah implementasi v103 dari `example/fix-critical=login` (folder `Protocol/`,
`Server/`, `DataAccess/`) dengan tambahan milik repo ini: skrip build/run/test, berkas
konfigurasi, dokumentasi, dan test suite. Yang **tidak** dipakai dari source itu adalah kode
*auto login*: server tidak lagi menulis Cognito identity ke registry Windows untuk memaksa client
masuk ke satu akun tertentu (lihat [8.2](#82-kalau-client-menampilkan-critical-login-error)).

Isi dokumen:

1. [Prasyarat](#1-prasyarat)
2. [Install .NET 10 SDK](#2-install-net-10-sdk)
3. [Ambil source code](#3-ambil-source-code)
4. [Build (Release, tanpa warning)](#4-build-release-tanpa-warning)
5. [Konfigurasi](#5-konfigurasi)
6. [Jalankan server](#6-jalankan-server)
7. [Windows Firewall & akses dari luar](#7-windows-firewall--akses-dari-luar)
8. [Menyambungkan client v103](#8-menyambungkan-client-v103)
9. [Admin console](#9-admin-console)
10. [Data pemain & world (SaveData)](#10-data-pemain--world-savedata)
11. [Menjalankan 24/7 (opsional)](#11-menjalankan-247-opsional)
12. [Troubleshooting](#12-troubleshooting)
13. [Update server](#13-update-server)
14. [Ringkasan command cepat](#14-ringkasan-command-cepat)

---

## 1. Prasyarat

| Kebutuhan | Keterangan |
| --- | --- |
| Windows 10/11 64-bit | tutorial ini memakai `cmd.exe` atau PowerShell |
| [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | **SDK**, bukan hanya runtime — `dotnet build` harus tersedia |
| Git (opsional) | kalau source diambil lewat `git clone` |
| Pixel Worlds v103 (PC) | client yang dipakai untuk uji |

Cek cepat di Command Prompt:

```bat
dotnet --version
```

Harus keluar angka `10.x.x`. Kalau "not recognized", lanjut ke bagian 2.

---

## 2. Install .NET 10 SDK

1. Buka <https://dotnet.microsoft.com/download/dotnet/10.0>.
2. Pilih **SDK x64** untuk Windows, download, lalu jalankan installer (Next → Install).
3. **Tutup semua jendela Command Prompt/PowerShell**, buka yang baru, lalu jalankan lagi:

   ```bat
   dotnet --info
   ```

   Baris pertama harus menampilkan `10.x.x` dan memuat `Windows ... x64`.

---

## 3. Ambil source code

```bat
cd %USERPROFILE%\Downloads
git clone https://github.com/kangrebahancuy-cmyk/cpixtopia.git
cd cpixtopia
```

Tanpa Git: buka repo di GitHub → **Code → Download ZIP** → extract → masuk ke foldernya.

Struktur penting:

```
cpixtopia\
├─ PixelWorldsServer2\          server (protocol v103) + folder Data
├─ tests\PixelWorldsServer2.Tests\   test suite (boleh dilewati)
├─ scripts\                    build.bat, run.bat, test.bat, fix-client-login.bat
├─ docs\                       dokumentasi ini
└─ config.txt                  port server
```

---

## 4. Build (Release, tanpa warning)

```bat
scripts\build.bat
```

Isi skripnya: `dotnet restore` lalu `dotnet build -c Release -warnaserror`. Kalau berakhir dengan
`Release build finished without warnings.` berarti siap.

Build manual (kalau mau lihat semua output):

```bat
dotnet build PixelWorldsServer2.sln -c Release
```

---

## 5. Konfigurasi

### 5.1 `config.txt` — hanya port

```txt
port|10001
```

* Pemisahnya `|` (format server v103). Nilai `port` harus 1–65535.
* Kalau file ini tidak ada atau tidak bisa dibaca, server memakai port **10001**.
* Semua baris lain diabaikan (boleh diberi komentar `#`).

### 5.2 `PixelWorldsServer2/appsettings.json` — lokasi data

```json
{
  "Database": {
    "DataPath": "SaveData"
  }
}
```

`SaveData` relatif terhadap folder kerja server. Struktur yang dibuat otomatis:

```
SaveData\
├─ Players\<playerId>.json      satu file per akun (bisa dibuka/diedit)
└─ Worlds\<NAMAWORLD>.json      satu file per world yang pernah dimuat
```

### 5.3 `PixelWorldsServer2/log4net.config` — log

Default: console berwarna + file `logs\logfile.txt` (rolling per menit, format `yyyyMMdd-HHmm`).
Tidak perlu diubah untuk pemakaian normal.

### 5.4 `PixelWorldsServer2/Data\` — WAJIB ada di samping executable

Folder ini berisi data permainan dan **tidak boleh dihapus**:

| File | Isi |
| --- | --- |
| `blocks-config.csv` | properti semua block (hit point, drop, dsb.) |
| `default-blocks-config.csv` | nilai default untuk block yang tidak ada di file di atas |
| `wearable-animation-storage.json` | hotspot animasi wearable |
| `PIXELSTATION.bin` | world Pixel Station (world utama) |
| `tutorial-world.bin` | template TUTORIAL1..TUTORIAL12 |

Build menyalin folder ini ke output (`bin\Release\net10.0\Data`), dan server otomatis pindah ke
folder itu saat start — jadi `SaveData\` dan `logs\` muncul di sebelah `PixelWorldsServer2.exe`.

---

## 6. Jalankan server

```bat
scripts\run.bat
```

Contoh output saat start:

```
Loading blocks config...
Blocks config successfully loaded in 137 milliseconds
Loading important worlds..
Loaded 12 worlds
Server is running on port 10001!
Admin console ready. Type 'help' for available commands.
Admin Console >
```

(`Loaded 12 worlds` = TUTORIAL1..TUTORIAL12; Pixel Station dimuat saat pemain pertama memasukinya.)

Server berjalan di jendela itu dan sekaligus menerima perintah admin (bagian 9). Untuk berhenti
dengan rapi (semua pemain & world disimpan): ketik `stop` lalu Enter, atau `Ctrl+C`.

Menjalankan langsung tanpa skrip:

```bat
cd PixelWorldsServer2
dotnet run -c Release
```

---

## 7. Windows Firewall & akses dari luar

Untuk main di komputer yang sama, **tidak perlu** membuka apa pun (client connect ke `127.0.0.1`).

Untuk teman di jaringan/Internet, buka port TCP server (default 10001):

```bat
netsh advfirewall firewall add rule name="PixelWorlds 10001" dir=in action=allow protocol=TCP localport=10001
```

Hapus lagi:

```bat
netsh advfirewall firewall delete rule name="PixelWorlds 10001"
```

Client di luar jaringan butuh port forwarding di router ke IP LAN komputer server.

---

## 8. Menyambungkan client v103

1. Jalankan server dulu (bagian 6) dan biarkan jendelanya terbuka.
2. Pastikan client Pixel Worlds versi **v103** (server menjawab `VChk` dengan `103`).
3. Buka client seperti biasa → login otomatis membuat akun baru `SUBJECT_XXXXXXX` (7 huruf acak).
   Nama ini bisa diganti di dalam game (`RenamePlayer`), asal 2–15 karakter dan belum dipakai.
4. Di daftar world, **Pixel Station** selalu tersedia. Mengunjunginya untuk pertama kali akan
   menandai tutorial sebagai selesai (sama seperti server v103 pembanding).

Akun dikenali lewat token 24 karakter yang dikirim server pada login pertama; client menyimpannya
sendiri, jadi restart server tidak membuat akun baru.

### 8.1 Kalau client menampilkan `Critical login error...`

Penyebabnya ada di sisi client: cache Cognito identity kosong sehingga client mencoba me-resolve
identity pool yang sudah tidak ada, dan berhenti **sebelum** mengirim paket logon ke server.

Perbaikannya sekali saja: jalankan

```bat
scripts\fix-client-login.bat
```

lalu tutup client **sepenuhnya** (termasuk dari Task Manager kalau perlu) dan buka lagi. Skrip ini
hanya menulis satu nilai di `HKCU\Software\Kukouri\Pixel Worlds` (tanpa hak admin). Kalau nilainya
sudah ada tetapi client tetap gagal:

```bat
scripts\fix-client-login.bat /force
```

### 8.2 Tentang "auto login"

Versi `example/fix-critical=login` menjalankan penulisan nilai registry di atas **otomatis** setiap
server start. Di repo ini kode itu **tidak dipakai**: server tidak mengubah registry dan tidak
memaksa client masuk ke akun tertentu. Konsekuensinya:

* Kalau registry belum pernah diisi, jalankan `scripts\fix-client-login.bat` manual (8.1).
* Setiap client yang connect tanpa token akan mendapat **akun baru**; untuk kembali ke akun lama,
  client harus mengirim token yang sama (biasanya otomatis, karena client menyimpan token-nya).

---

## 9. Admin console

Konsol ini aktif di jendela server (`Admin Console >`). Perintahnya:

| Perintah | Fungsi |
| --- | --- |
| `help` atau `?` | daftar perintah |
| `list` atau `players` | pemain online (id, nama, gems, rank, world, IP) |
| `worlds` | world yang sedang dimuat beserta jumlah pemain dan ukurannya |
| `getinfo <nama\|id>` | detail pemain (online atau offline) |
| `givegems <nama\|id> <n>` | tambah/kurangi gems (angka negatif mengurangi) |
| `setgems <nama\|id> <n>` | set gems ke jumlah tertentu |
| `setrank <nama\|id> <none\|moderator\|admin\|influencer>` | ubah rank |
| `setadmin`, `setmod`, `setvip` | singkatan untuk rank admin / moderator / influencer |
| `save` | simpan semua pemain dan world sekarang |
| `stop` / `shutdown` | simpan lalu hentikan server |

Pemain dikenali dengan nama atau player id 24 karakter (yang tampil di `list`).

**Catatan**: server v103 ini tidak punya command chat di dalam game (`/help`, `/give`, dst.). Chat
pemain hanya di-broadcast ke pemain lain di world yang sama. Semua administrasi lewat admin console.

---

## 10. Data pemain & world (SaveData)

* Pemain disimpan sebagai JSON: `SaveData\Players\<playerId>.json` (nama, gems, inventory, tutorial,
  statistik, dsb.).
* World disimpan sebagai JSON: `SaveData\Worlds\<NAMAWORLD>.json`.
* Perubahan tersimpan saat `save`, saat server dihentikan dengan `stop`/`Ctrl+C`, dan saat player
  disconnect.
* **Reset total**: hentikan server, hapus folder `SaveData`, jalankan lagi (world Pixel Station akan
  dibuat ulang dari `Data\PIXELSTATION.bin`).
* **Backup**: cukup salin folder `SaveData`.

---

## 11. Menjalankan 24/7 (opsional)

Cara paling sederhana: buat file `start-server.bat` di root repo

```bat
@echo off
cd /d "%~dp0"
:loop
scripts\run.bat
echo Server berhenti, restart dalam 5 detik...
timeout /t 5 /nobreak >nul
goto loop
```

lalu daftarkan ke Task Scheduler (Task Scheduler → Create Task → Triggers: *At startup*; Actions:
start `start-server.bat`; centang *Run whether user is logged on or not*).

---

## 12. Troubleshooting

| Gejala | Penyebab & solusi |
| --- | --- |
| `Cannot start server: port 10001 is already in use` | port dipakai proses lain (atau server lama masih jalan). Tutup prosesnya, atau ubah `port` di `config.txt` |
| `Failed to load blocks config!` | folder `Data\` tidak ada di samping executable. Jalankan lewat `scripts\run.bat` (bukan menyalin exe sendirian), atau build ulang |
| Server start tapi client tidak bisa connect | client dan server harus memakai port yang sama; client v103 PC connect ke `127.0.0.1` — pastikan tidak ada firewall pihak ketiga yang memblokir loopback |
| `Critical login error...` di client | lihat [8.1](#81-kalau-client-menampilkan-critical-login-error) |
| Client balik ke loading saat masuk world | lihat log server (`logs\logfile.txt`) — baris `[OUT]` memuat paket yang dikirim; kirim 40 baris terakhir + `Player.log` client (`%USERPROFILE%\AppData\LocalLow\Kukouri\Pixel Worlds\`) |
| `Packet from ... has no valid message count` | client mengirim paket rusak/tidak dikenal; server menutup koneksi itu saja |
| Pemain hilang setelah restart | data hanya ditulis saat save/stop; jangan hentikan proses dengan menutup jendela paksa |
| Log terlalu ramai (`[IN]`/`[OUT]` tiap paket) | ubah level di `log4net.config` (`<level value="ALL"/>` → `INFO` atau `WARN`) |

Lokasi log:

* console jendela server,
* `PixelWorldsServer2\bin\Release\net10.0\logs\logfile.txt` (atau di samping exe kalau di-publish).

---

## 13. Update server

```bat
git pull
scripts\build.bat
scripts\run.bat
```

Kalau `git pull` menolak karena ada perubahan lokal:

```bat
git status
git stash
git pull
git stash pop
```

Data pemain tidak tersentuh oleh update (ada di `SaveData\`, di luar Git).

---

## 14. Ringkasan command cepat

| Tugas | Perintah |
| --- | --- |
| Build Release | `scripts\build.bat` |
| Jalankan server | `scripts\run.bat` |
| Jalankan test suite | `scripts\test.bat` |
| Perbaiki login client (sekali) | `scripts\fix-client-login.bat` |
| Buka port firewall | `netsh advfirewall firewall add rule name="PixelWorlds 10001" dir=in action=allow protocol=TCP localport=10001` |
| Lihat pemain online | ketik `list` di jendela server |
| Simpan semua data | ketik `save` di jendela server |
| Stop dengan rapi | ketik `stop` di jendela server |
| Reset semua data | hapus folder `SaveData` saat server berhenti |
| Log server | `PixelWorldsServer2\bin\Release\net10.0\logs\logfile.txt` |
