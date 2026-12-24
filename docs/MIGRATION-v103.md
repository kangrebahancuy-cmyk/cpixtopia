# PixelWorldsServer2 — migrasi ke .NET 10 untuk client v103

Dokumen ini menjelaskan **apa yang diaudit, apa yang diubah, mengapa diubah, dan apa yang
dipertahankan**. Semua keputusan mengikuti aturan: audit dulu, jangan rewrite borongan, jangan
hapus fitur, jangan ubah protokol/DB tanpa bukti.

Status verifikasi ada di [`FINAL-REPORT.md`](FINAL-REPORT.md).

> ## ⚠️ Putaran 16 — arah proyek berubah: source v103 dipakai utuh
>
> Sampai putaran 15 server ini adalah **port** dari kode lama (`World/`, `Networking/`,
> `DataManagement/`) dengan tambalan demi tambalan, dan client tetap kembali ke loading saat masuk
> world. Karena `example/fix-critical=login` ternyata berisi **dua** implementasi dan yang benar-benar
> jalan adalah yang v103 (`Protocol/`, `Server/`, `DataAccess/`), seluruh isi folder itu sekarang
> **dipakai apa adanya** sebagai server:
>
> | Yang diambil | Keterangan |
> | --- | --- |
> | `Protocol/`, `Server/`, `DataAccess/`, `Data/`, `appsettings.json`, `log4net.config`, `Program.cs`, `.csproj` | utuh dari `example/fix-critical=login/PixelWorldsServer2` (150+ file) |
> | Kode lama (`World/`, `Networking/`, `Player/`, `Database/`, `Kernys.Bson/`, `DiscordBot.cs`) | tetap ada di proyek, **tidak dipakai** jalur v103 — sama seperti di source aslinya, di mana keduanya hidup berdampingan |
> | `ClientLoginCompatibility.cs` + pemanggilannya di `Program.cs` | **dihapus** (permintaan eksplisit: jangan ada auto login ke akun dev/admin) |
> | Admin console | ikut dari source v103 (`Server/Admin/AdminConsole.cs`), fitur yang sama dengan console lama repo ini (list, worlds, getinfo, givegems, setgems, setrank/setadmin/setmod/setvip, save, stop) |
> | `config.txt`, `scripts/*`, `tests/*`, `docs/*` | milik repo ini, dipertahankan & disesuaikan |
>
> Akibatnya: penyimpanan pindah dari SQLite (`pixelworlds.db`) ke JSON per pemain/world di
> `SaveData/`, command chat in-game (`/help`, `/item`, …) hilang karena source v103 tidak punya
> console chat, dan test suite ditulis ulang untuk protokol v103 (TCP + BSON sungguhan).
>
> Baris 1–44 di bawah adalah **riwayat** perbaikan pada port lama; dibiarkan sebagai catatan karena
> banyak akar masalahnya masih menjelaskan mengapa perilakunya berbeda dari source v103.

---

## 1. Kondisi awal repositori (hasil audit)

| Area | Temuan |
| --- | --- |
| Target framework | `netcoreapp3.1` (EOL), `System.Data.SQLite.Core` (native, tidak jalan di .NET modern tanpa build 32/64-bit) |
| Event loop | Tidak ada kelas `EventManager`. Setiap paket diproses langsung di thread I/O TCP → satu paket lambat memblokir client lain, tidak ada timeout/supervisi, exception mematikan koneksi |
| TCP server | Tidak ada kelas `TcpServer`. Listener dibuat di dalam `PWServer`; kalau port 10001 dipakai, proses tetap "terlihat jalan" tanpa listener (tidak ada exit code) |
| Admin console | **Tidak ada implementasinya sama sekali** di repo asli (tidak dihapus, memang belum pernah ditulis). Hanya `Console.ReadLine` untuk stop |
| `Shutdown()` | Menutup SQLite **sebelum** menyimpan player/world, tidak menutup listener, tidak menunggu task background |
| `WorldManager.CheckAll` | Membuat daftar world yang harus di-unload tapi **tidak pernah mengisi daftar itu** → world tidak pernah di-unload |
| `WorldSession.Serialize()` | Menimpa `WiringLayerHits` (data wiring hilang setiap save) |
| `SQLiteManager.Close()` | NullReferenceException kalau dipanggil dua kali |
| `CanFitItem` | Contoh implementasi di repo referensi (`example/Pixel-Worlds-Server-main`) mengubah inventory saat *mengecek* kapasitas |
| `Player.Save()` | Tidak menyimpan `Name`/`Pass` |
| `PlayerInventory.Add` | Mengabaikan sisa stack (item hilang kalau inventory penuh) |
| `/login` | Menulis `CognitoID` + `Token` ke log (**kebocoran kredensial**) |
| `/pay` | Menerima nominal < 50, > 9.999.999, `NaN`, transfer ke diri sendiri, dua transfer paralel |
| `/gm` | Menagih 100 gems walaupun pesan gagal dikirim / kosong |
| `/item` | Bisa mengambil item yang dijual di Shop secara gratis |
| `/clearinv` | Ada di kode tapi **tidak muncul di `/help`** |
| `/seed` | **Tidak ada** di repo asli, tidak ada di kedua repo referensi. Hanya ada satu `case` kosong |
| Flood | Command macro bisa mengirim ratusan `/pay` per detik (tidak ada budget) |
| `MsgLabels`/protokol | Sudah sesuai v103 dan **tidak diubah** |

---

## 2. Struktur baru (putaran 1–15, port lama — lihat catatan putaran 16 di atas)

```
PixelWorldsServer2/
├─ Program.cs                     entry point, argumen --root/--port, Ctrl+C/SIGTERM, exit code
├─ Networking/
│  ├─ FeatherNet.cs               listener + client + framing paket (perbaikan lifecycle)
│  ├─ BsonHelper.cs               pembacaan BSON bertipe aman (tidak pernah melempar)
│  └─ Server/
│     ├─ EventManager.cs          BARU: antrian event per-player + worker + timeout
│     ├─ PWServer.cs              orkestrasi: start, tick, cache player, shutdown berurutan
│     ├─ AdminConsole.cs          BARU: console admin (list, getinfo, givegems, ...)
│     ├─ AccountHelper.cs         BARU: login/registrasi/merge akun Cognito ↔ akun lokal
│     └─ Handler/
│        ├─ MessageHandler.cs     decoder paket v103 (semua message ID asli dipertahankan)
│        └─ PlayerCommands.cs     parser + semua command chat
├─ Player/{Player,PlayerInventory}.cs
├─ World/{WorldSession,WorldManager}.cs
├─ DataManagement/{ServerConfig,ItemDB}.cs
├─ Database/SQLiteManager.cs      Microsoft.Data.Sqlite
└─ DiscordBot.cs
```

`EventManager` dan "TcpServer" **tidak ada** di repo asli, jadi keduanya diimplementasikan dari nol
(logika listener TCP ada di `FeatherNet.cs`, yang sudah ada sebelumnya).

---

## 3. Protokol v103 — apa yang dipertahankan

**Versi client: 103.** Nilai `VN` yang dijawab ke `VChk` sekarang default **103** (`gameversion` di
`config.txt`), sama dengan repo referensi `example/Pixel-Worlds-Server-main`
(`VersionNumber = 103`) dan sama dengan client yang dipakai user. Sebelumnya nilai ini 92.
Kalau client lain dipakai, nilai ini bisa diubah tanpa rebuild.

Tidak ada paket baru, tidak ada perubahan urutan field. Identifier dan field yang dipakai:

| Paket masuk | Jawaban | Catatan |
| --- | --- | --- |
| `VChk` (`Ver`) | `VN` (`V`) | `DefaultProtocolVersion` dibalas apa adanya |
| `GPd` | `LoginTokenUpdate` (bila perlu) + `GPd` | login Cognito **atau** login token; lihat §3a |
| `GPd` → balasan | `pD` | dokumen pemain lengkap untuk v103, lihat §3b |
| `TTjW` | `TTjW` + `JR` | `SUCCESS` / `UNAVAILABLE` / `INVALID_NAME` |
| `Gw` | `GWC` | world di-*serialize* lalu LZMA-compress sebelum dikirim |
| `LW` | `LW` | leave world |
| `WCM` | `BGM` | broadcast chat |
| `HiB` / `HiBB` | `DB` | destroy block |
| `SB` / `SBB` / `SBW` | `SB`/`SBB`/`SBW` | set block |
| `MP` | `MP` | movement |
| `SY` | `SY` | sync time |
| `P` | `P` | ping |
| wearables | `WU` / `WR` | tetap |

Paket **`WREU`** dan **`BcsU`** tidak pernah dibuat/dikirim (dilarang).

### 3a. Dua gaya login

| Gaya client | Paket `GPd` berisi | Perilaku server |
| --- | --- | --- |
| Client dengan Cognito (client asli) | `CoID` + `Tk` | `AccountHelper.LoginPlayer` — lookup berdasarkan Cognito ID, token lama dipakai ulang kalau token berubah (tidak membuat akun duplikat) |
| Client seperti `example/Pixel-Worlds-Server-main` (tanpa Cognito) | hanya `Tk` | `AccountHelper.LoginByToken` — token yang dikenal → akun yang sama; token kosong/asing → akun baru + paket `LoginTokenUpdate` berisi token 24 karakter yang disimpan client |

Sebelumnya server **menolak** login tanpa `CoID`, sehingga client tipe kedua tidak bisa masuk
sama sekali. Token disimpan di kolom `Token` yang sudah ada (tanpa perubahan skema).

### 3b. Isi `pD` untuk v103

`pD` dibangun dari prototipe yang sudah ada di `player.dat` (capture dokumen pemain) lalu field
yang dikelola server ditimpa (`UN`, `gems`, `bcs`, `slots`, `inv`, `playerAdminStatusKey`,
`tutorialState`, `spots`). Setelah itu `EnsureV103PlayerDataFields` menambahkan **33 field yang
dipakai client v103 tapi tidak ada di capture lama**, dengan nilai default yang sama seperti
`PlayerDataResponse.cs` di repo referensi — misalnya `cZv`, `WGtKey`, `WGiKey`,
`alreadyBoughtOneTimeItems`, `starter`, `cGFee`, `cGBee`, `Tutorial2..11currentStep`,
`Tutorial2..11trackQuestStepProgress`, `Tutorial5InventorySizeKey`,
`Tutorial8/9questVisitedWorldsListKey`, `tutorialIDListKey` (11 world tutorial), `ftueSoldItemIDsKey`.

Balasan luar `GPd` juga dilengkapi field yang dikirim repo referensi: `ID`, `U`, `UN`, `rUN`,
`pD`, `Email`, `EmailVerified`, `WN` (array), `BPl`, `NV` (62), `WV` (225), `Wo`.
Sebelumnya balasan ini diambil apa adanya dari capture lama (`player.dat`) dan hanya `pD`, `U`,
`rUN`, `Wo`, `Email`, `EmailVerified` yang ditimpa.

Perbaikan yang bersifat *defensif* (tidak mengubah format): `mc` divalidasi `1..128`, field
yang hilang/tipe salah memakai default, satu pesan rusak tidak lagi mematikan koneksi, chat
non-command > 512 karakter dibuang.

---

## 4. Model konkurensi baru

`EventManager` (baru):

* satu `Channel`/antrian per player → **event satu player diproses berurutan**;
* worker tiap player berjalan independen → **player lain tidak terblokir**;
* setiap event dibungkus `try/catch`, exception dicatat dan antrian tetap hidup;
* event yang antri terlalu lama dibuang dengan peringatan (timeout supervision);
* `StopAsync(timeout)` menyelesaikan antrian, membatalkan worker, tidak meninggalkan task zombie;
* batas `MaxQueuedEvents` mencegah memori membengkak kalau client spam.

`FeatherNet`:

* task accept dan task baca per client disimpan dan diawasi; exception tidak lagi jadi *unobserved*;
* `Stop()` membatalkan token, menutup listener lalu semua socket;
* kalau bind port gagal → `Start(out error)` mengembalikan `false` dengan pesan jelas, `Program`
  keluar dengan **exit code 1** dan **tidak pernah** mencetak "server berjalan".

---

## 5. Urutan shutdown (sesuai permintaan)

`PWServer.ShutdownAsync(reason)` — idempoten, aman dipanggil dari thread mana pun:

1. `fServer.Stop()` — berhenti menerima koneksi baru dan menutup socket;
2. batalkan game loop periodik dan tunggu (maks 3 s);
3. `EventManager.StopAsync(5000)` — selesaikan event yang sedang jalan;
4. `SaveAll()` — simpan semua player + semua world yang loaded;
5. `WorldManager.Clear()` lalu `SQLiteManager.Checkpoint()` + `Close()`;
6. set exit code, tandai `shutdownComplete`, `Program` keluar.

Dipicu oleh `Ctrl+C`, `SIGTERM`, command console `stop`, atau `Dispose()`.

---

## 6. Format data — tidak berubah

* **Tabel** `players` tetap sama: `ID, Name, CognitoID, Token, IP, Country, Gems, ByteCoins,
  Settings, Inventory, Pass, OPStatus, BSON`. Tidak ada kolom dihapus/diganti. Yang ditambahkan
  hanya `CREATE INDEX IF NOT EXISTS` (aditif, tidak menyentuh data).
* **Inventory** tetap blob 6 byte per item (`short itemID, short flags, short amount`) di kolom
  `Inventory`, format lama tetap bisa dibaca.
* **BSON** player (`player.dat` + patch) tetap format lama. Satu kunci baru `starterGiven`
  ditambahkan **di dalam BSON** (bukan skema DB) supaya `/clearinv` tidak dibatalkan oleh
  pemberian starter item saat login berikutnya. Akun lama tanpa kunci ini tetap mendapat
  starter item satu kali seperti sebelumnya.
* **World** tetap file biner yang sama (`WiringLayerHits` tidak lagi tertimpa). File rusak
  di-*rename* ke `.corrupt` lalu world di-generate ulang, bukan crash.

---

## 7. Konfigurasi & cara menjalankan

`config.txt` di root (lihat `config.example.txt`):

```ini
port=10001
gameversion=92
maxplayers=200
autosave_seconds=60
max_queued_events=256
enable_discord_bot=false
discord_token=
enable_beta_message=true
```

Semua kunci lama tetap diterima; nama alternatif (`autosave_interval`, `max_players`,
`protocol_version`, `discord_enabled`, `token`) juga diterima.

```bash
./scripts/build.sh                       # restore + build Release, warning = error
./scripts/run.sh                         # port dari config.txt (10001)
./scripts/run.sh --port 10002            # override port
./scripts/test.sh                        # test suite
./scripts/test.sh Pay                    # filter nama test
dotnet run --project PixelWorldsServer2 -- --root /path/ke/data
```

Data dicari relatif terhadap `--root` (default: direktori kerja). Jadi binary bisa dijalankan
dari root repo **atau** dari `bin/Release/net10.0/` selama `--root` diberikan.

---

## 8. Command chat player (semua di `PlayerCommands.cs`)

| Command | Perubahan |
| --- | --- |
| `/help` | menampilkan semua command player (termasuk `/clearinv`), format `usage`, tanpa command admin |
| `/item <id>` | ID divalidasi terhadap `items.txt`, item Shop ditolak, drop 999 untuk item yang tidak bisa di-inventory, posisi/tile divalidasi |
| `/find <kata...>` | multi-kata, case-insensitive, maks 10 hasil, hasil kosong aman |
| `/register <nama> <pass>` | validasi 3–24 alfanumerik, nama `Subject_` ditolak, duplikat (`COLLATE NOCASE`) ditolak, akun Cognito tidak rusak, data tamu di-merge |
| `/login <nama> <pass>` | migrasi akun legacy, **tidak pernah menulis kredensial ke log**, force resync |
| `/gm <pesan>` | biaya 100 gems hanya kalau broadcast benar-benar terkirim, pesan kosong ditolak, cooldown 5 s |
| `/spin` | hasil 0–35 dihitung **di server**, tidak ada reward karangan, cooldown 1 s |
| `/pay <nama> <jumlah>` | 50..9.999.999, hanya angka, tidak boleh diri sendiri, target harus online, `lock (transferLock)` → tidak ada transfer ganda, cooldown 1 s, saldo dicek sebelum transfer |
| `/clearinv` | benar-benar mengosongkan, disimpan ke DB, mengirim update inventory, lalu resync |
| `/seed` | **tidak ada implementasi yang bisa diverifikasi** → sengaja **tidak** dibuat. Lihat `FINAL-REPORT.md` |
| lainnya | `/help`, `/item`, `/find`, `/register`, `/login`, `/gm`, `/spin`, `/pay`, `/clearinv` |

Parser: `Split` → trim + collapse spasi → case-insensitive → validasi jumlah argumen → input
> 220 karakter (`MaxCommandLength`) atau > 32 argumen ditolak. Chat biasa (tanpa `/`) tidak terpengaruh.

Anti-spam: budget 40 command / 10 detik per player (satu pesan peringatan per window), plus
cooldown per command seperti tabel di atas.

---

## 9. Admin console (`AdminConsole.cs`)

| Command | Keterangan |
| --- | --- |
| `help` / `?` | daftar command |
| `list` | daftar player online (nama, user id, world) |
| `getinfo <nama\|id>` | detail player (gems, bytecoins, rank, world, IP) |
| `givegems <nama> <jumlah>` | tambah/kurangi gems, tersimpan ke DB, tidak pernah negatif |
| `setgems <nama> <jumlah>` | set nilai absolut (termasuk 0) |
| `setrank <nama> <player\|moderator\|influencer\|admin>` | ubah `OPStatus` dan `Settings` |
| `save` | simpan semua player + world sekarang |
| `worlds` | daftar world yang loaded (nama, pemain, owner) |
| `stop` | shutdown berurutan lalu exit |

Validasi argumen ketat: jumlah argumen salah, angka bukan angka, player tidak dikenal → pesan
error jelas dan **tidak** ada perubahan data. Command admin dan command chat player dipisah
total (dua kelas berbeda, dua jalur berbeda).

---

## 10. Daftar bug + akar masalah + perbaikan

| # | Gejala | Akar masalah | Perbaikan |
| --- | --- | --- | --- |
| 1 | server tidak bisa di-build di .NET modern | `netcoreapp3.1` + `System.Data.SQLite` | `net10.0` + `Microsoft.Data.Sqlite` (API dibungkus `SQLiteManager`) |
| 2 | data hilang setelah shutdown | `Close()` dipanggil sebelum save | urutan shutdown baru |
| 3 | port terpakai tapi server "jalan" | error bind diabaikan | `Start(out error)`, `Program` → exit 1 |
| 4 | satu client lambat membekukan semua | parsing di thread I/O | `EventManager` per-player |
| 5 | world tidak pernah di-unload | `CheckAll` tidak mengisi daftar | daftar removal benar-benar diisi |
| 6 | wiring world hilang tiap save | `Serialize` menimpa `WiringLayerHits` | field ditulis sekali, benar |
| 7 | crash saat world file korup | load tanpa guard | backup `.corrupt` + regenerate |
| 8 | item hilang saat inventory penuh | `Add` mengabaikan sisa | `TryAdd` mengembalikan `leftover` + `AddResult` |
| 9 | `CanFitItem` mengubah inventory | pengecekan == penambahan | pengecekan murni (tidak ada mutasi), `CanFitItem`/`TryAdd` dipisah |
| 10 | token Cognito bocor ke log | `Util.Log("CognitoID: ... Token: ...")` | dihapus, hanya user id yang dicatat |
| 11 | `/pay` bisa minus/NaN/self/duplikat | validasi tidak ada | validasi + `transferLock` + saldo dicek |
| 12 | `/gm` menagih walau gagal | charge sebelum kirim | charge setelah broadcast sukses |
| 13 | `/item` item Shop gratis | tidak ada cek Shop | `ItemDB`/`Shop` dicek |
| 14 | transfer item client bisa > yang dimiliki | jumlah dipercaya dari client | dibatasi `amount` yang dimiliki |
| 15 | guest bisa "hidup lagi" setelah dihapus | disconnect menyimpan ulang | `suppressSave` |
| 16 | crash `HandleSetBlock` di tile kosong | `tile` tidak dicek null | guard null |
| 17 | crash `HandleTryToJoinWorld` tanpa nama | string kosong dipakai langsung | validasi nama world |
| 18 | flood command | tidak ada budget | budget 40/10 s per player |
| 19 | starter item kembali setelah `/clearinv` | `Items.Count == 0` dianggap akun baru | flag `starterGiven` di BSON |
| 20 | lock world hilang saat dihancurkan | tidak dikembalikan ke inventory | langsung ditambahkan ke inventory, sisa di-drop |
| 21 | client v103 menolak login ("versi tidak didukung") | server menjawab `VN` = 92 | default `gameversion` = 103 (sama dengan `example/Pixel-Worlds-Server-main`) |
| 22 | client tanpa Cognito tidak bisa login | logon menolak `GPd` tanpa `CoID` | `LoginByToken` + paket `LoginTokenUpdate` |
| 23 | client v103 bisa kehilangan field (tutorial, camera zoom, dll.) | `pD` hanya berisi 7 field | `pD` = prototipe capture + 33 field v103 + override dari database |
| 24 | build gagal: `error NU1903` (SQLitePCLRaw 2.1.11, CVE-2025-6965) | `Microsoft.Data.Sqlite 10.0.0` menarik `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 yang membawa SQLite < 3.50.2 | pin `SQLitePCLRaw.bundle_e_sqlite3` **2.1.12** (di luar rentang terdampak, tetap mayor 2) di kedua csproj |
| 25 | build gagal: `CS0114`, `CS0660`, `CS0661` di `Kernys.Bson/SimpleBSON.cs` | kode lama: `BSONArray.Contains` menyembunyikan member virtual; `BSONValue` punya `==`/`!=` tanpa `Equals`/`GetHashCode` | `override` pada `Contains`, tambah `Equals`/`GetHashCode` yang tetap memakai perbandingan referensi (perilaku tidak berubah) |
| 26 | build gagal: `CS0246: SQLiteManager could not be found` di `AccountHelper.cs` | `SQLiteManager` ada di namespace `PixelWorldsServer2.Database`, file baru belum meng-import-nya | tambah `using PixelWorldsServer2.Database;` |
| 27 | `/gm halo<TAB>dunia` dianggap command tak dikenal | parser membuang semua `char.IsControl` (tab ikut terbuang) | tab/CR/LF dinormalisasi menjadi spasi |
| 28 | pesan `/login` sukses tidak pernah sampai ke client | sesi dikeluarkan dari cache sebelum antrean paket di-flush (flush hanya terjadi dari cache tick) | `p.removeFromCacheAfterReply` + flush (`p.Tick()`) sebelum `RemovePlayerFromCache` |
| 29 | `/find` tidak menemukan kata yang hanya sebagian (mis. `stone b`) | pencarian hanya substring utuh | setiap kata cocok bila terkandung di nama atau menjadi awalan salah satu kata nama (tanpa fuzzy/typo guessing) |
| 30 | Client PC v103 berhenti dengan `Critical login error...` sebelum mengirim `GPd` (log server: `Version check` ada, `logged in` tidak pernah) | Cognito identity client di `HKCU\Software\Kukouri\Pixel Worlds` kosong → client mencoba me-resolve identity pool yang sudah tidak ada, exception terjadi di sisi client | server mengisi identity lokal `us-east-1:00000000-...-000000000001` saat start (hanya bila kosong, tidak menimpa yang ada), `scripts\fix-client-login.bat` untuk manual, `--no-client-identity` untuk mematikan |
| 31 | Client v103 diputus tepat saat logon, lalu `Critical login error...` | `ProcessBSONPacket` memutus koneksi bila `mc ≤ 0`, padahal client mengirim `{"mc": 0}` (batch kosong, heartbeat) terus-menerus; server asli hanya memakai `mc` sebagai batas loop | `mc == 0` = no-op (trace) + ringkasan tiap 100 batch; `mc` tak terbaca → coba dispatch isi paket lalu abaikan (10 berturut-turut baru memutus); byte paket bermasalah disimpan ke `rejected-packet.bin` |
| 32 | client tidak pernah mengirim `GPd`, hanya batch kosong berulang | server mengirim paket `p` ke client yang **belum login** (tiap tick, tanpa dedupe di sisi client) — kedua server pembanding tidak melakukannya | ping hanya untuk player yang sudah ada (`p.SendPing()`), cabang `else client.Send(ping)` dihapus dari `Tick()` dan `OnPing` |
| 33 | jawaban `VChk` bisa salah versi (client berhenti tepat setelah version check) | versi hanya bisa diubah lewat `config.txt` | tambah `--game-version <n>`; `example/fix-critical=login` menjawab 92, `example/Pixel-Worlds-Server-main` 103 |
| 34 | server membombardir client dengan `p` (30-60 paket/detik) | port pertama meniru `Tick()` lama secara harfiah: `needsPing()` (15 ms) → kirim `p` tiap tick; server asli hanya ping saat ada data yang sedang ditulis | interval ping per client (`PingIntervalMs`, default 1000 ms), `--ping-interval-ms <n>`, `--no-ping`; ping tidak lagi menulis satu baris trace per paket |
| 35 | tidak jelas kenapa koneksi putus (client menutup / timeout / framing rusak) | log hanya `Client disconnected: <ip>.` | log menyebut alasan, lama koneksi, paket terakhir dari client, dan jumlah ping: `Client disconnected: 127.0.0.1 (the client closed the connection; connected 2s, last packet 'ST', 2 ping(s) sent).` |
| 36 | sulit memisahkan "isi `pD` kita salah" dari "client menolak `GPd` karena hal lain" | tidak ada cara menguji balasan `GPd` tanpa mengubah kode | `--login-replay`: jawab `GPd` dengan paket rekaman dari server asli di `player.dat` (diagnostik, default mati) |
| 37 | client masuk lobby lalu memutus koneksi tepat setelah paket world `GWC`; `Player.log` client: `Destination array was not long enough` + `PACKET ERROR!` | ukuran world dikirim sebagai `WorldSizeSettings` (nama di server lama `PixelWorldsServer2/World/WorldSession.cs`). Referensi v103 (`example/Pixel-Worlds-Server-main` → `GetWorldResponse`, dan `fix-critical=login/Protocol/Packet/Response/GetWorldResponse.cs`) memakai **`WorldSizeSettingsType`**. Tanpa key itu client menganggap world 0x0, mengalokasikan array layer kosong, lalu gagal menyalin 9600 byte `BlockLayer` | kirim `WorldSizeSettingsType` **dan** `WorldSizeSettings` (kompatibilitas dua arah), plus `WorldGravityMode {GM:0}` dan `WorldRandomEvents {Count:0}` |
| 38 | field `WiringLayerHitBuffers` tidak pernah terkirim | bug salin-tempel: `wObj["WiringLayerHits"] = layerHitBuffers[3];` menulis key yang sama dua kali | key diperbaiki menjadi `WiringLayerHitBuffers`; test memeriksa keempat array hit buffer berukuran 4800 |
| 39 | balasan `GPd` kita (92 field `pD`, `slots`=400, `inv` hasil serialisasi kita, plus field rekayasa seperti `Tutorial2..11currentStep`) membuat client berhenti di layar logon, sedangkan balasan rekaman server asli (`--login-replay`) **berhasil** sampai lobby | dokumen `pD` rekaman server asli hanya berisi 50 field dan **tidak** memuat `UN`; client menolak field/override tambahan itu | balasan default = **mode capture**: paket `GPd` disusun dari rekaman (`player.dat`) — `pD` dikirim apa adanya, hanya `U`/`UN`/`rUN` dari akun kita. Jalur database (inventory, koin, gems, `slots`, FTUE) tetap tersedia via `--pd-full` |
| 40 | client kembali ke loading awal saat masuk world (0.1.6) | paket `GWC` kita masih memakai bentuk server lama: tidak ada `WorldSizeSettingsType`, memakai `WorldSizeSettings`, enum layout/background/weather/lighting/gravitasi ditulis sebagai angka lepas atau `Count` yang salah, plus key rating legacy (`WorldRatingsKey`, `RatingBoardCountKey`, `WorldTagKey`, ...). Referensi (`example/fix-critical=login` → `Protocol/Packet/Response/GetWorldResponse.cs`) menulis urutan key yang berbeda dan **tanpa** key rating itu | `WorldSession.Serialize()` ditulis ulang sebagai transkripsi `GetWorldResponse`: `ID`, `World`, `WorldLayoutType{Count}`, `WorldBackgroundType{Count}`, `WorldWeatherType{Count}`, `WorldLightingType{Count}`, `WorldMusicIndex{Count}`, `WorldGravityMode{GM}`, `WorldStartPoint{x,y}`, `WorldSizeSettingsType{WorldSizeX,WorldSizeY}`, empat layer, empat `*LayerHits`, empat `*LayerHitBuffers`, `Collectables{Count,C{id}}`, `WorldRandomEvents{Count}`, `PlantedSeeds{}`, `WorldItems{}`, `InventoryId`, `WorldItemId` |
| 41 | kompresi world beda dengan server pembanding | `Util.LZMAHelper.CompressLZMA` memaksa `DictionarySize = 512000` sebelum menulis properti coder | disamakan dengan `Protocol/Utils/LZMATools.cs`: properti default encoder + 5 byte properti + `Int64` ukuran asli |
| 42 | client menutup koneksi tepat setelah `[GWC]`, `Player.log` penuh `PACKET ERROR!` | `GSb` (data scoreboard), `A`, `iEC`, `ULS`, `gLSI`, `WREU`, `TState`, `GFLi` dijawab (`GSb` di-*echo*, sisanya dijawab ping) — server pembanding mengabaikannya total (`IgnoredPacket`) | kesembilan ID itu diabaikan tanpa jawaban; test baru memastikan tidak ada balasan |
| 43 | pemain "diam" setelah world terkirim (paket tidak pernah keluar) | `HandleGetWorld` menyetel `isLoadingWorld = true` dan hanya `GSb` yang membatalkannya, padahal loop tick melewati player yang `isLoadingWorld` → semua paket (`rOP`, `AnP`, chat) tetap di antrean | flag tidak lagi disetel setelah GWC (server pembanding tidak punya gate ini), `p.Tick()` langsung dipanggil |
| 44 | `JR` (join result) bisa berarti lain di client | enum lama: `UNAVAILABLE = 2` (di client = *too many players in world*), `MAINTENANCE = 3` | enum disamakan dengan `Protocol/Constants/WorldJoinResult.cs` (0..10, `UNAVAILABLE = 8`), balasan `TTjW` juga membawa `WN` + `WB` seperti `TryToJoinWorldResponse` |

---

## 8. Struktur setelah putaran 16 (source v103 utuh)

```
PixelWorldsServer2/
├─ Program.cs                     Generic Host: DI, log4net, config.txt (port), console admin
├─ Protocol/
│  ├─ Constants/                  enum v103 (BlockType, TutorialState, WorldJoinResult, ...)
│  ├─ Packet/Request|Response/    DTO paket v103 + serializer khusus (GetWorldResponse, ...)
│  ├─ Players|Worlds/             model world/collectable/seed/item
│  └─ Utils/                      NetStrings, LZMATools, ConfigData, PositionConversions, ...
├─ Server/
│  ├─ ServerHostedService.cs      load TUTORIAL1..12, bind port, supervise TCP, simpan saat stop
│  ├─ Network/TcpServer.cs        framing [int32][BSON], validasi mc, queue per pemain
│  ├─ Event/EventManager.cs       antrian event per pemain + EventHandler semua paket
│  ├─ Worlds/{World,WorldManager}.cs
│  ├─ Players/{Player,PlayerManager}.cs
│  └─ Admin/AdminConsole(.Service).cs
├─ DataAccess/                    penyimpanan JSON (SaveData/Players, SaveData/Worlds)
├─ Data/                          blocks-config.csv, PIXELSTATION.bin, tutorial-world.bin, ...
├─ Networking/, World/, Player/, Database/, Kernys.Bson/, DiscordBot.cs
│                                 kode lama yang ikut source v103, tidak dipakai jalur v103
└─ appsettings.json, log4net.config
```

Pemetaan kebutuhan → berkas:

| Kebutuhan | Berkas |
| --- | --- |
| Paket world `GWC` | `Protocol/Packet/Response/GetWorldResponse.cs` (+ `GetWorldCompressedResponse.cs`) |
| Logon `GPd`, join world, block, chat, dsb. | `Server/Event/EventHandler.cs` |
| Framing & lifecycle koneksi | `Server/Network/TcpServer.cs` |
| Urutan shutdown (stop listener → event → save) | `Server/ServerHostedService.cs` |
| Admin console | `Server/Admin/AdminConsole.cs` |
| Penyimpanan pemain/world | `DataAccess/Database.cs` |
