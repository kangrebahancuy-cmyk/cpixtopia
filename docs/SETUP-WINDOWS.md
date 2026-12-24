# Tutorial setup di Windows — PixelWorldsServer2 (.NET 10, client v103)

Panduan langkah demi langkah menjalankan server ini di **Windows 10/11 64-bit**, dari nol sampai
client bisa login. Ditulis untuk client yang sama dengan repo referensi
`example/Pixel-Worlds-Server-main`, yaitu **Pixel Worlds v103**.

> Kalau client Anda bukan v103, ubah nilai `gameversion` di `config.txt` (lihat bagian 5).
> Server ini menjawab paket `VChk` dengan angka tersebut, jadi harus sama dengan versi client.

---

## 1. Prasyarat

| Kebutuhan | Keterangan |
| --- | --- |
| Windows 10/11 64-bit | Windows Server 2019+ juga bisa |
| **.NET 10 SDK** | wajib (bukan hanya runtime, karena kita build dari source) |
| Git (opsional) | untuk `git clone`; kalau tidak ada, download ZIP |
| Client Pixel Worlds **v103** | versi yang support `example/Pixel-Worlds-Server-main` |
| Akses jaringan | port 10001 (TCP) harus bisa diakses client |

Disk yang dibutuhkan: sekitar 300 MB (SDK) + 20 MB (source + database).

---

## 2. Install .NET 10 SDK

**Cara cepat (winget, Windows 10 1809+ / Windows 11):**

```bat
winget install --id Microsoft.DotNet.SDK.10 -e
```

**Cara manual:** buka <https://dotnet.microsoft.com/download/dotnet/10.0>, pilih
**SDK x64** untuk Windows, jalankan installer, lalu **tutup dan buka ulang** terminal.

**Verifikasi** (buka `cmd` atau PowerShell baru):

```bat
dotnet --version
```

Harus mencetak `10.x.x`. Kalau muncul "dotnet is not recognized", PATH belum ter-refresh —
restart terminal atau restart Windows.

> Alternatif: install **Visual Studio 2022** dengan workload *.NET desktop development* — SDK-nya
> ikut terpasang.

---

## 3. Ambil source code

**Dengan Git:**

```bat
cd C:\
mkdir PWServer
cd PWServer
git clone https://github.com/kangrebahancuy-cmyk/cpixtopia.git
cd cpixtopia
```

**Tanpa Git:** download ZIP repo → extract ke `C:\PWServer\cpixtopia`.
Hindari folder yang mengandung karakter aneh atau OneDrive-sync (bisa mengunci file database).

Struktur folder yang penting:

```
cpixtopia\
├─ items.txt               (wajib, sudah ada di repo)
├─ player.dat              (wajib, sudah ada di repo)
├─ config.example.txt      (contoh konfigurasi)
├─ PixelWorldsServer2\     (source server)
├─ tests\                  (test suite)
├─ scripts\                (build.sh/run.sh/test.sh + versi .bat untuk Windows)
└─ docs\                   (dokumentasi)
```

Folder `maps\` dan file `pixelworlds.db` **dibuat otomatis** saat server pertama kali jalan.

---

## 4. Build (Release, tanpa warning)

Dari folder repo:

```bat
scripts\build.bat
```

Atau manual:

```bat
dotnet restore PixelWorldsServer2.sln
dotnet build PixelWorldsServer2.sln -c Release --no-restore -warnaserror
```

Kalau berhasil, akan ada (cek dengan `dir`):

```bat
dir PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe
```

```
PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe
```

> **Penting:** kalau build masih `failed`, file `.exe` **tidak ada**, jadi menjalankannya akan
> menghasilkan `'PixelWorldsServer2.exe' is not recognized`. Selesaikan semua error build dulu.

Jalankan test suite (opsional tapi disarankan):

```bat
scripts\test.bat
scripts\test.bat /pay      (hanya test yang namanya mengandung "/pay")
```

---

## 5. Konfigurasi `config.txt`

Copy contohnya sekali:

```bat
copy config.example.txt config.txt
```

Isi default dan artinya:

```ini
port|10001                 # port TCP server (default 10001)
gameversion|103            # HARUS sama dengan versi client (v103 → 103)
maxplayers|200
autosave_seconds|60        # simpan otomatis tiap 60 detik
max_queued_events|256      # batas antrian event per player
enable_discord_bot|false
discord_token|
enable_beta_message|true
```

Kalau `config.txt` tidak ada, server membuatnya otomatis dengan nilai default di atas.
Port bisa juga dioverride saat start: `scripts\run.bat --port 10002`.

---

## 6. Jalankan server

Dari folder repo:

```bat
scripts\run.bat
```

Manual:

```bat
dotnet run --project PixelWorldsServer2\PixelWorldsServer2.csproj -c Release -- --root "%CD%"
```

Atau langsung dari hasil build (tidak perlu SDK lagi). `--root` **harus** menunjuk folder yang
berisi `items.txt`, `player.dat`, dan `config.txt` — yaitu folder repo Anda (contoh di sini
`D:\cpixtopia`):

```bat
cd /d D:\cpixtopia\PixelWorldsServer2\bin\Release\net10.0
PixelWorldsServer2.exe --root D:\cpixtopia
```

Kalau folder repo dan folder build berbeda drive/folder, path `--root` tetap ke folder repo.

Kalau startup berhasil, console akan menampilkan konfigurasi, versi, dan:

```
Server listening on port 10001 (protocol version 103).
```

**Hentikan server** dengan `Ctrl+C` atau ketik `stop` di console. Shutdown berurutan: stop listener
→ stop game loop → selesaikan event → simpan semua player & world → tutup database. Jangan menutup
jendela console dengan tombol X kalau masih ada pemain online (data akan disimpan pada autosave
terakhir, tapi shutdown rapi lebih aman).

---

## 7. Windows Firewall & akses dari luar

Saat pertama kali server bind port, Windows biasanya menampilkan dialog Firewall — pilih
**Allow access** untuk **Private networks** (dan Public kalau perlu).

Kalau dialog tidak muncul, tambahkan rule manual (jalankan **Command Prompt as Administrator**):

```bat
netsh advfirewall firewall add rule name="PixelWorldsServer2 10001" dir=in action=allow protocol=TCP localport=10001
```

Cek port benar-benar listen:

```bat
netstat -ano | findstr :10001
```

Kalau ingin diakses dari internet, forward TCP 10001 di router ke IP LAN komputer ini
(IP lokal: `ipconfig`). Untuk publik biasanya perlu port lain / VPS — ingat buka juga di firewall
VPS.

---

## 8. Menyambungkan client v103

1. Pastikan client yang dipakai adalah **Pixel Worlds v103** (client yang sama dengan yang
   support `example/Pixel-Worlds-Server-main`).
2. Di client, arahkan server ke **IP komputer server** dan **port 10001**.
   - Satu komputer: `127.0.0.1` (atau IP LAN, mis. `192.168.1.10`).
   - Client Android di Wi-Fi yang sama: pakai IP LAN komputer server.
3. Login. Alur yang diharapkan di console:

```
[LOG] Version check from 192.168.1.20 (answered 103).
[LOG] Player 'SUBJECT_XXXXXXXX' (ID 1) logged in from 192.168.1.20.
[LOG] Player with userID: 1 is trying to join world 'TUTORIAL2' ...
```

### Catatan penting soal login (v103)

Ada dua gaya login yang **dua-duanya didukung** server ini:

| Gaya client | Yang dikirim client | Yang dilakukan server |
| --- | --- | --- |
| Client dengan Cognito (client asli / tidak dipatch) | `CoID` + `Tk` | lookup/daftar akun berdasarkan Cognito ID |
| Client seperti contoh di `example/Pixel-Worlds-Server-main` (tanpa Cognito) | hanya `Tk` (token) | server menerbitkan token lewat paket `LoginTokenUpdate` (24 karakter), client menyimpannya dan mengirim balik di login berikutnya |

Kalau client berhenti di layar loading **sebelum** sampai ke server (mis. gagal Cognito di sisi
client), itu masalah client/patch, bukan server — cek log server: kalau tidak ada baris
`Version check` sama sekali, paket client tidak pernah sampai.

### 8.1 Kalau client menampilkan `Critical login error...`

Pesan itu dibuat oleh **client**, bukan server, jadi penyebabnya bisa di client (patch/Cognito/versi)
atau di balasan server. Untuk memastikan, jalankan server dengan **mode trace**:

```bat
scripts\run.bat --trace
```

Lalu ulangi login dan cari baris-baris ini di console / `log.txt`, **berurutan**:

| # | Baris yang harus muncul | Artinya kalau muncul | Artinya kalau TIDAK muncul |
| --- | --- | --- | --- |
| 1 | `Client connected: <ip>.` | koneksi TCP client sampai ke server | firewall / IP / port salah — protokol belum dilibatkan sama sekali |
| 2 | `Version check from <ip> (answered 103).` | handshake versi ok | client berhenti sebelum kirim `VChk` (biasanya Cognito/patch client) |
| 3 | `[TRACE] GPd request from <ip>: N field(s), Tk=..., CoID=...` | client meminta data player; bentuk `Tk`/`CoID` menunjukkan alur login yang dipakai | client tidak pernah minta data player (sisi client) |
| 4 | `Player '<nama>' (ID n) logged in from <ip>.` | server sudah menjawab `GPd` lengkap | handler kita gagal/exception — lihat `[ERROR] Failed to handle message 'GPd'` |
| 5 | `[WARN] Unhandled message '<ID>' from <ip>` | client meminta paket yang belum kita dukung — ID-nya adalah petunjuk | — |

Arti tiap kemungkinan:

- **Hanya (1) yang muncul** → paket client tidak sampai / ditolak. Cek juga baris
  `invalid frame length ... - closing connection` (framing rusak).
- **(1)+(2) muncul, lalu `Critical login error...` tanpa (3)** → client berhenti di sisinya sendiri:
  paling sering karena **Cognito identity client kosong** (lihat **8.2**) atau versi client ≠
  `gameversion` di `config.txt` (samakan, mis. `103`, lalu restart).
- **(1)-(3) muncul, (4) tidak** → handler `GPd` kita melempar exception. Kirim blok log berisi
  `[ERROR] Failed to handle message 'GPd' ...` beserta stack-trace-nya.
- **(1)-(4) semua muncul** dan client tetap gagal → balasan kita yang ditolak client. Dengan
  `--trace` server menulis dua file berisi BSON **persis** yang dikirim: `login-gpd.bin` (paket
  `GPd`) dan `login-pd.bin` (isi `pD`). Kirim keduanya untuk dianalisis.
- **(1)-(4) muncul, lalu client mengirim `ST` dan langsung menutup koneksi**, berulang tiap
  ±1 detik (gejala putaran 11) → client menerima `GPd` tetapi tidak mau lanjut ke lobby. Urutan
  uji yang disarankan:
  1. **Log client** (paling menentukan). Buka
     `%USERPROFILE%\AppData\LocalLow\Kukouri\Pixel Worlds\Player.log`, ambil 60 baris terakhir
     yang mengandung `Exception` / `NullReference` / `Critical`, dan kirim potongan itu. Pesan
     "Critical login error" dibuat di client, jadi stack-trace-nya ada di file ini, bukan di server.
  2. **Uji apakah isi `pD` kita yang salah** (tanpa perlu ubah kode): jalankan server dengan
     balasan `GPd` yang direkam dari server asli (`player.dat`):

     ```bat
     scripts\run.bat --trace --login-replay
     ```

     Kalau client **tetap** gagal, masalahnya bukan isi `pD` kita. Kalau client **lanjut**,
     isi `pD` buatan kita yang perlu diperbaiki — kirim `login-pd.bin`.
  3. **Jangan matikan ping.** `p` dari server itu wajib: kalau ping dimatikan (`--no-ping`) client
     diam setelah `ST` lalu diputus server karena timeout 15 detik. Default 1 ping/detik sudah benar
     (`--ping-interval-ms`), dan `--no-ping` hanya alat diagnosis.
  4. **Balasan `pD` bawaan sudah diperbaiki di 0.1.6.** Default sekarang **mode capture**: paket
     `GPd` disusun dari balasan rekaman server asli (`player.dat`) — dokumen `pD` dikirim apa
     adanya dan hanya identitas di level atas (`U`, `UN`, `rUN`) yang diisi dari akun kita. Ini
     persis bentuk paket yang terbukti membuat client sampai ke lobby, jadi `--login-replay` tidak
     perlu lagi. Data dari database (inventory, gems, koin, `slots`, field FTUE) hanya dikirim
     kalau flag ini dipakai:

     ```bat
     scripts\run.bat --trace --pd-full
     ```

     Kalau `--pd-full` membuat client berhenti lagi, laporkan — kita bagi per field. Jangan pakai
     `--pd-full` saat ingin main normal sampai itu terbukti aman.
- **Client kembali ke loading awal saat masuk world** (di `Player.log` ada `PACKET ERROR!`) → paket
  `GWC` tidak cocok dengan client. Yang diperbaiki di **0.1.7** setelah membandingkan langsung dengan
  `example/fix-critical=login`:
  1. `WorldSizeSettingsType` (bukan `WorldSizeSettings`) — client membaca ukuran world dari situ;
     tanpa itu array layer berukuran 0 dan penyalinan 9600 byte data blok gagal.
  2. Urutan + set key paket world disamakan dengan `Protocol/Packet/Response/GetWorldResponse.cs`,
     termasuk `WorldGravityMode {GM}`, `WorldRandomEvents {Count}`, `PlantedSeeds`, `WorldItems`,
     `InventoryId`, `WorldItemId`; key rating legacy dibuang.
  3. `GSb` (data scoreboard) tidak lagi dijawab. Server pembanding mengabaikannya
     (`IgnoredPacket`); *echo* `GSb` membuat client melempar exception saat masih memuat world.
     `A`, `iEC`, `ULS`, `gLSI`, `WREU`, `TState`, `GFLi` juga diabaikan tanpa jawaban.
  4. Paket tidak lagi ditahan setelah `GWC`: `HandleGetWorld` dulu menyetel `isLoadingWorld = true`
     dan hanya `GSb` yang membatalkannya, sehingga `rOP`/`AnP`/chat tidak pernah terkirim.
  5. Kompresi LZMA disamakan dengan `Protocol/Utils/LZMATools.cs` (properti default encoder).
  6. Balasan `TTjW` membawa `WN` + `WB`, dan enum `JR` disamakan dengan `WorldJoinResult` v103.

  Kalau `0.1.7` masih kembali ke loading, jalankan `scripts\run.bat --trace`, lalu kirim 30 baris
  terakhir log server + 60 baris terakhir `Player.log`, dan coba juga `--pd-full` (server pembanding
  mengirim seluruh `pD` dari database, bukan rekaman).
- **Ada `[WARN] Unhandled message '<ID>'`** tepat sebelum error → client menunggu jawaban paket
  yang belum diimplementasikan; itulah yang harus ditambahkan.
- **`{mc: 0}` (batch kosong) itu normal.** Client v103 memang mengirim BSON
  `0D 00 00 00 10 'm' 'c' 00 00 00 00 00 00` (framing 17 byte) terus-menerus; itu heartbeat.
  Server mengabaikannya (dulu: memutus koneksi → `Critical login error...`). Log tidak dipenuhi
  baris ini; tiap 100 paket muncul satu ringkasan:

  ```
  [LOG] 100 empty message batches from 127.0.0.1 (98,5/s) - the client is waiting for something, it has not sent any message yet.
  ```

  Kalau baris itu muncul terus dan **tidak ada** `GPd request` / `logged in`, berarti client masih
  berhenti di sisinya sendiri — lanjut ke **8.2**.
- **Ada `[WARN] Invalid message count (...)` / `Invalid BSON packet (no 'mc')`** → paket client
  benar-benar rusak/bentuknya tak dikenal. Server mencoba memakai pesan yang ada di dalamnya, dan
  kalau tidak ada yang bisa dipakai paket itu hanya diabaikan (10 berturut-turut baru memutus).
  Byte aslinya ditulis ke `rejected-packet.bin`, dan baris log-nya menyebut tipe BSON + daftar key:

  ```
  [WARN] Invalid message count (7, bson type Int32) from 127.0.0.1: keys=[mc,m0].
  [WARN] Rejected packet (137 bytes) from 127.0.0.1 written to rejected-packet.bin: 89 00 00 00 ...
  ```

  Kirim baris itu + file `rejected-packet.bin` — dari situ struktur paket client bisa dibaca
  persis.

Data yang perlu dikirim kalau masih gagal:

1. potongan console dari `Client connected` sampai pesan error (atau `log.txt`),
2. file `login-gpd.bin` dan `login-pd.bin` (kalau ada), serta `rejected-packet.bin` kalau ada
   (byte mentah paket yang ditolak server),
3. jenis client: **client v103 yang sudah dipatch** untuk private server (mis. yang dipakai
   `example/Pixel-Worlds-Server-main`) atau client resmi (Play Store / Steam)? Client resmi
   **tidak bisa** login ke private server karena melakukan autentikasi ke server Social First
   sebelum mengirim paket apa pun.
4. versi client (mis. `1.0.x — 103`).

Matikan lagi `--trace` setelah diagnosis selesai: log menjadi sangat panjang (satu baris per paket).

### 8.2 Akar masalah paling sering: Cognito identity client kosong

Kalau log menunjukkan **(1)** `Client connected` dan **(2)** `Version check ... answered 103`, tetapi
**(3)** `GPd request` **tidak pernah muncul**, client berhenti di sisinya sendiri. Penyebab yang
paling sering untuk client **PC (Steam/Windows) v103**:

- client menyimpan **Cognito identity** di registry
  `HKCU\Software\Kukouri\Pixel Worlds`,
  value `CognitoIdentity:IdentityId:us-east-1:b9d5be2b-8fae-4bc6-8a4b-e35fab411d76_h774736173`
  (REG_BINARY berisi UTF-8 identity + `NUL`);
- kalau value itu **kosong**, client mencoba me-resolve identity pool di AWS yang sudah tidak ada →
  login gagal **sebelum** mengirim `GPd` → layar `Critical login error...`.

**Fix otomatis (Windows).** Saat start, server mengisi identity lokal
`us-east-1:00000000-0000-0000-0000-000000000001` kalau value di atas kosong. Value yang sudah terisi
**tidak pernah** ditimpa. Pesan yang muncul di console:

```
Client login fix: stored a local Cognito identity in 'CognitoIdentity:IdentityId:...' (HKCU\Software\Kukouri\Pixel Worlds).
Client login fix: restart the Pixel Worlds client if it was already open, then log in again.
```

Setelah itu **tutup client sepenuhnya** (bukan minimize), buka lagi, lalu login.

**Cek versi client.** Value di key itu juga menunjukkan build client yang terpasang. Server
mencetak nama-nama value-nya saat start (`Client login fix: the client registry holds these
values: ...`), atau jalankan manual:

```bat
reg query "HKCU\Software\Kukouri\Pixel Worlds"
```

Kalau client Anda ternyata **bukan v103** (mis. build v92 seperti yang dilayani
`example/fix-critical=login`, yang menjawab `Version = 92`), jawaban `VChk` harus disamakan —
kalau tidak, client berhenti tepat setelah version check. Ubah `gameversion` di `config.txt`
**atau** jalankan sekali dengan flag (tanpa mengedit file):

```bat
scripts\run.bat --game-version 92
scripts\run.bat --game-version 103
```

Ciri di log: dengan versi yang salah, `Version check ... (answered N)` muncul lalu client berhenti
tanpa pernah mengirim `GPd` (hanya batch kosong/heartbeat).

**Manual** (kalau server jalan di komputer lain, atau fix otomatis dimatikan):

```bat
scripts\fix-client-login.bat            REM hanya mengisi kalau masih kosong
scripts\fix-client-login.bat /force     REM timpa value yang sudah ada
reg query "HKCU\Software\Kukouri\Pixel Worlds" /v "CognitoIdentity:IdentityId:us-east-1:b9d5be2b-8fae-4bc6-8a4b-e35fab411d76_h774736173"
```

Matikan fix otomatis: `scripts\run.bat --no-client-identity`.

Kalau setelah ini log **masih** berhenti di `Version check` tanpa `GPd request`: jalankan client
sekali, tutup, lalu cek lagi value di atas — kalau client mengosongkannya lagi, jalankan
`scripts\fix-client-login.bat /force` dan langsung buka client.

Sumber fix ini: `example/fix-critical=login/PixelWorldsServer2/ClientLoginCompatibility.cs`
(implementasi di repo ini: `PixelWorldsServer2/ClientLoginCompatibility.cs`).

---

## 9. Admin console (di jendela server)

Ketik langsung di console server, lalu Enter:

```
help
list
getinfo Subject_ABCD1234
givegems Subject_ABCD1234 500
setgems Subject_ABCD1234 100
setrank Subject_ABCD1234 admin        (player|moderator|influencer|admin)
worlds
save
stop
```

Command admin **hanya** ada di console server, tidak bisa dipakai dari chat in-game.

---

## 10. Command chat player (in-game)

```
/help
/item <id>
/find <kata...>
/register <nama> <password>
/login <nama> <password>
/gm <pesan>            (biaya 100 gems)
/spin
/pay <nama> <jumlah>   (minimal 50, maksimal 9.999.999)
/clearinv
```

`/seed` **tidak diimplementasikan** (tidak ada implementasi yang bisa diverifikasi di repo asli
maupun repo referensi) — lihat `docs/FINAL-REPORT.md`.

---

## 11. Menjalankan 24/7 (opsional)

**Cara paling mudah:** buat file `start-server.bat` di `C:\PWServer`:

```bat
@echo off
cd /d C:\PWServer\cpixtopia
PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe --root "C:\PWServer\cpixtopia" >> server.log 2>&1
```

lalu jadwalkan lewat **Task Scheduler** → *Create Task* → trigger *At startup* → action
*Start a program* → pilih `start-server.bat` → centang **Run whether user is logged on or not**.

**Sebagai service Windows:** gunakan [NSSM](https://nssm.cc/):

```bat
nssm install PixelWorldsServer2 "C:\PWServer\cpixtopia\PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe"
nssm set PixelWorldsServer2 AppParameters "--root C:\PWServer\cpixtopia"
nssm set PixelWorldsServer2 AppDirectory "C:\PWServer\cpixtopia"
nssm start PixelWorldsServer2
```

**Backup:** cukup copy `pixelworlds.db` + folder `maps\` (hentikan server dulu, atau gunakan
command `save` lalu copy). Semua data player (gems, bytecoins, rank, inventory, password) ada di
`pixelworlds.db`; world ada di `maps\*.map`.

---

## 12. Troubleshooting

| Gejala | Penyebab & solusi |
| --- | --- |
| `'dotnet' is not recognized` | SDK belum terpasang atau PATH belum refresh → install .NET 10 SDK, buka terminal baru |
| `error NETSDK1045: ... does not support targeting .NET 10.0` | SDK yang terpasang lebih lama → `dotnet --list-sdks`, install SDK 10 |
| `warning NU1903: Package 'SQLitePCLRaw.lib.e_sqlite3' ... has a known high severity vulnerability` lalu build gagal (`-warnaserror`) | paket transitif 2.1.11 membawa SQLite < 3.50.2 (CVE-2025-6965). Repo ini sudah mem-pin `SQLitePCLRaw.bundle_e_sqlite3` **2.1.12**; kalau masih muncul, pakai cache lama → `dotnet nuget locals all --clear` lalu `dotnet restore PixelWorldsServer2.sln --force` |
| `'PixelWorldsServer2.exe' is not recognized` | build belum sukses (lihat error di atas) atau Anda berada di folder yang salah. Exe ada di `<repo>\PixelWorldsServer2\bin\Release\net10.0\`; pastikan `dir PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe` menemukan filenya |
| `--root C:\PWServer\cpixtopia` padahal repo ada di `D:\cpixtopia` | `--root` menunjuk folder data. Pakai path repo yang benar: `--root D:\cpixtopia` (folder yang berisi `items.txt`/`player.dat`/`config.txt`) |
| Build masih error **persis sama** padahal sudah dikabarkan diperbaiki | folder kerja belum ter-update (branch PR belum di-pull) → lihat bagian 13 dan jalankan `git log --oneline -1`; kalau bukan `70c7e44`, jalankan `git fetch` + `git checkout arena/ee4dca1c-cpixtopia` + `git pull --ff-only` |
| `NU1301` / restore gagal | tidak ada internet atau proxy memblokir NuGet → coba `dotnet nuget list source`, sementara pakai jaringan lain |
| Console: **port 10001 sudah dipakai** dan proses langsung **exit code 1** | port dipakai proses lain → `netstat -ano | findstr :10001` lalu `taskkill /PID <pid> /F`, atau jalankan `scripts\run.bat --port 10002` (dan arahkan client ke port itu) |
| Client "connecting..." terus, log server kosong | firewall / port forward / IP salah; cek `netstat -ano | findstr :10001` dan rule firewall |
| Client menampilkan "update required"/"versi tidak didukung" | `gameversion` di `config.txt` tidak sama dengan versi client → set `103` (atau sesuai client), restart |
| Client menampilkan **`Critical login error...`** | pesan dari client; penyebabnya harus ditentukan dari log server → jalankan `scripts\run.bat --trace` dan ikuti tabel di **bagian 8.1** |
| Client stuck setelah login, tidak masuk lobby | client gagal di tahap Cognito (sisi client), atau client bukan v103 → pakai client yang sama dengan `example/Pixel-Worlds-Server-main` |
| Log berhenti di `GPd answered ...` lalu client kirim `ST` dan disconnect tiap ±1 detik | client menolak balasan `GPd`. Lihat log client (`%USERPROFILE%\AppData\LocalLow\Kukouri\Pixel Worlds\Player.log`), lalu uji `scripts\run.bat --trace --login-replay` (pakai balasan rekaman dari `player.dat`) — lihat 8.1 |
| Terlalu banyak baris `36B [p]` di log | build lama mengirim satu ping per tick (30-60/detik). Build sekarang: maksimal 1 ping/detik (`--ping-interval-ms`). Jangan pakai `--no-ping` untuk main normal — tanpa ping client diputus |
| Client kembali ke loading awal saat masuk world (`Player.log`: `PACKET ERROR!`) | paket `GWC` tidak sesuai client v103. 0.1.7 memakai bentuk paket server pembanding (`example/fix-critical=login`), mengabaikan `GSb`/`A`/`iEC`/`ULS`/`gLSI`/`WREU`, dan tidak lagi menahan paket setelah world. Pastikan log memuat `Version 0.1.7` + build features `reference-world-packet, silent-ignored-requests` |
| Masih kembali ke loading walau `0.1.7` | coba kirim `pD` penuh seperti server pembanding: `scripts\run.bat --trace --pd-full` (server pembanding mengirim seluruh dokumen pemain dari database, bukan rekaman) |
| Inventory/gems di client tidak sama dengan database | default 0.1.6 memakai mode capture (isi `pD` rekaman). Jalankan dengan `--pd-full` untuk data dari database |
| `Could not open the SQLite database` | folder read-only / file DB terkunci antivirus atau OneDrive → pindahkan folder ke `C:\PWServer` di luar OneDrive |
| `player.dat has no pD document` (warning) | `player.dat` tidak ada/rusak → pastikan file asli dari repo ada di folder `--root` |
| World tidak bisa dibuka / kosong | folder `maps\` tidak bisa ditulis → cek izin folder; file rusak otomatis di-rename `.corrupt` dan world dibuat ulang |
| Console berantakan / karakter aneh | jalankan `chcp 65001` sebelum start (UTF-8) |
| Server mati sendiri | cek `server.log`/console untuk exception; laporkan dengan log lengkap |

---

## 13. Update server (wajib sebelum build ulang)

Perubahan hanya ada di branch PR, **belum** di `main`. Kalau perilaku server tidak berubah sama
sekali setelah "sudah pull", hampir pasti pull-nya tidak jalan dan folder kerja masih berisi kode
lama.

### 13.1 Pull yang benar (satu perintah, tanpa komentar di belakangnya)

```bat
cd /d D:\cpixtopia
git status
git branch --show-current
git pull --ff-only origin arena/ee4dca1c-cpixtopia
git log --oneline -1
```

> **Penting:** jangan menempelkan komentar di belakang perintah `git`. Di `cmd.exe`,
> `git pull --ff-only origin arena/ee4dca1c-cpixtopia   REM catatan` **bukan** komentar — `REM`,
> `catatan`, dst. dibaca git sebagai nama branch tambahan dan hasilnya:
> `fatal: couldn't find remote ref REM`. Kalau muncul pesan itu, **tidak ada** yang ter-update.

`git status` harus bersih (kalau ada perubahan lokal: `git stash` atau `git checkout -- .`), dan
`git branch --show-current` harus `arena/ee4dca1c-cpixtopia`.

### 13.2 Cek cepat: build yang jalan itu build baru atau lama

Setiap build mencetak satu baris sidik jari di console:

```
[SERVER at ...]: Build features: client-login-registry-fix, empty-batch-ok, no-pre-login-ping, --game-version, --trace, --no-client-identity
```

Cara paling cepat memastikan build baru:

```bat
scripts\run.bat --help
```

* Build baru: ada baris `--game-version <n>` dan `--no-client-identity` di daftar opsi.
* Build lama: `Unknown argument '--game-version' (ignored)` → pull belum jalan.

Tanda lain build lama: baris `[WARN] Invalid message count (0, bson type Int32)` muncul untuk paket
`{"mc": 0}` (build baru menganggapnya heartbeat dan tidak menulis warning), dan masih ada
`[TRACE] -> ... 36B [p]` sebelum client login (build baru tidak mengirim ping ke client yang belum
login).

### 13.3 Cek isi file (opsional)

```bat
findstr /C:"SQLitePCLRaw.bundle_e_sqlite3" PixelWorldsServer2\PixelWorldsServer2.csproj
findstr /C:"ClientLoginCompatibility" PixelWorldsServer2\Program.cs
findstr /C:"game-version" PixelWorldsServer2\Program.cs
```

### 13.4 Baru setelah itu build & jalankan

```bat
dotnet nuget locals all --clear
scripts\build.bat
scripts\test.bat
scripts\run.bat
```

Database dan world **tidak** perlu dimigrasi: format `players` (SQLite) dan file `maps\*.map`
tidak berubah pada migrasi .NET 10 ini.

---

## 14. Ringkasan command cepat

| Tugas | Command |
| --- | --- |
| Build Release | `scripts\build.bat` |
| Jalankan test | `scripts\test.bat` |
| Jalankan server | `scripts\run.bat` |
| Jalankan di port lain | `scripts\run.bat --port 10002` |
| Jalankan dengan **trace paket** (diagnosis login) | `scripts\run.bat --trace` |
| Jawab `VChk` dengan versi lain (uji cepat) | `scripts\run.bat --game-version 92` |
| Uji balasan `GPd` rekaman dari server asli | `scripts\run.bat --trace --login-replay` |
| Kirim data player dari database (inventory, gems, FTUE) | `scripts\run.bat --trace --pd-full` |
| Matikan keep-alive `p` dari server (hanya diagnosis, client akan diputus) | `scripts\run.bat --no-ping` |
| Atur interval keep-alive `p` (ms) | `scripts\run.bat --ping-interval-ms 2000` |
| Fix `Critical login error...` (client PC) | `scripts\fix-client-login.bat` (lihat 8.2) |
| Matikan fix registry otomatis | `scripts\run.bat --no-client-identity` |
| Jalankan dari hasil build | `PixelWorldsServer2\bin\Release\net10.0\PixelWorldsServer2.exe --root C:\PWServer\cpixtopia` |
| Cek port | `netstat -ano | findstr :10001` |
| Stop rapi | `Ctrl+C` atau `stop` di console |
