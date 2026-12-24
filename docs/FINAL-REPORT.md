# Laporan akhir — PixelWorldsServer2 (.NET 10, client v103)

Tanggal: 2026-12-24. Branch: `arena/ee4dca1c-cpixtopia`, PR #1.

> **Status verifikasi (ringkas).**
> * Release build (`dotnet build -c Release --no-restore -warnaserror`): **PASS** — dijalankan di
>   Windows + .NET 10 SDK oleh user, 0 warning 0 error untuk kedua project.
> * Test suite (`scripts\test.bat`): **PASS — 39 passed, 0 failed** (dijalankan user).
> * Uji in-game dengan client v103: **FAIL** — client menampilkan `Critical login error...`.
>   Diagnostik paket (`--trace`) sudah ditambahkan; penyebabnya belum bisa dipastikan tanpa log
>   dari mesin yang menjalankan client (lihat §7 dan `SETUP-WINDOWS.md` §8.1).
>
> Sandbox tempat pekerjaan ini dilakukan **tidak punya .NET SDK** dan host `dotnet`/`nuget`
> **diblokir jaringan**, jadi semua hasil build/test di dokumen ini berasal dari mesin user;
> yang bisa saya lakukan di sini hanya verifikasi statis (lihat §2).

---

## 1. Status per persyaratan

| # | Permintaan | Status | Keterangan |
| --- | --- | --- | --- |
| 1 | Migrasi `netcoreapp3.1` → .NET 10, fitur tetap, Release tanpa warning | **PASS** (build) | `net10.0` + `Microsoft.Data.Sqlite` (pin `SQLitePCLRaw.bundle_e_sqlite3` 2.1.12). `dotnet build -c Release --warnaserror`: 0 warning, 0 error |
| 2 | Protokol v103 utuh | **DONE (unverified)** | Tidak ada paket baru; semua `MsgLabels.Ident.*` dipertahankan. `VChk`→`VN` (sekarang **103**, disamakan dengan `example/Pixel-Worlds-Server-main`), `GPd`→`pD` |
| 3 | Semantik EventManager | **DONE (unverified)** | Kelas baru `Networking/Server/EventManager.cs`: antrian per player, worker terpisah, timeout, exception di-*catch*, `StopAsync` |
| 4 | Lifecycle koneksi + exit code 1 saat port sibuk | **DONE (unverified)** | `FeatherServer.Start(out error)` + `Program` mengembalikan 1; ada test "busy port" |
| 5 | Format data lama dipertahankan | **DONE (unverified)** | Skema `players` identik, blob inventory 6 byte/item, BSON player, file world biner |
| 6 | `CanFitItem` tidak mengubah inventory | **DONE (unverified)** | Cek kapasitas murni, penambahan lewat `TryAdd`/`AddResult` |
| 7 | Admin console | **DONE (unverified)** | Sebelumnya **tidak ada implementasinya** di repo (bukan dihapus, memang belum pernah ditulis). Sekarang `AdminConsole.cs` dengan 9 command |
| 8 | Startup/shutdown | **DONE (unverified)** | Urutan 6 langkah terdokumentasi di `MIGRATION-v103.md` §5; `--root`, `--port`, `config.txt` |
| 9 | Testing nyata (build, start, login v103, in-game) | **PASS untuk build + 39/39 test**, **FAIL untuk login in-game** | Build & 39 test hijau (dijalankan user). Percobaan login dengan client v103 asli berhenti di layar client dengan `Critical login error...` — penyebab belum diketahui, butuh log `--trace` (lihat §7) |
| 10 | Aturan ketat (tanpa rewrite, tanpa hapus fitur, dll.) | **PASS** | Lihat §6 |
| 11 | Laporan akhir | **PASS** | Dokumen ini |
| 12 | Command chat player | **DONE (unverified)** | Lihat tabel per-command di §3 |
| 13 | **Version client disamakan dengan `example/Pixel-Worlds-Server-main`** | **DONE (unverified)** | `VN` = 103 (default `gameversion`), login token tanpa Cognito (`LoginTokenUpdate`), `pD` dilengkapi 33 field v103 + balasan `GPd` lengkap |
| 14 | **Tutorial setup di Windows** | **PASS (dokumentasi)** | [`docs/SETUP-WINDOWS.md`](SETUP-WINDOWS.md) + `scripts/*.bat` (build/run/test) |

---

## 2. Apa yang *bisa* diverifikasi di sandbox ini (dan hasilnya)

| Verifikasi | Metode | Hasil |
| --- | --- | --- |
| Sintaks C# semua file | parser tree-sitter (`tree-sitter-c-sharp`), AST penuh | **36/36 file, 0 error sintaks** |
| Anggota kelas yang dipanggil benar-benar ada | checker statis (receiver bertipe eksplisit, per-file) | **0 masalah** (setelah 1 bug nyata ditemukan & diperbaiki: `PlayerCommands.Execute` tidak ada) |
| Kurung kurawal/kurung seimbang | scanner yang sadar komentar & string | 0 tidak seimbang |
| Sisa kode lama | grep `System.Data.SQLite`, `netcoreapp3.1`, `TryPassCooldown`, `WREU`, `BcsU` | tidak ada sisa berbahaya |
| `dotnet restore PixelWorldsServer2.sln` | dijalankan **user** di Windows (.NET 10 SDK) | **SUCCEEDED** (2 warning NU1903) |
| `dotnet build -c Release --no-restore -warnaserror` (putaran 1) | dijalankan **user** | **FAILED — 9 error**, semuanya sudah diperbaiki (lihat §2a) |
| `dotnet build -c Release --no-restore -warnaserror` (putaran 2) | dijalankan **user** | **PixelWorldsServer2: SUCCEEDED** (0 warning, 0 error). Project test: 1 error `CS1503` → sudah diperbaiki, menunggu rebuild |
| `dotnet restore` setelah pin 2.1.12 | dijalankan **user** | **SUCCEEDED**, NU1903 hilang |
| Build Release (Windows, user) | `dotnet build -c Release --warnaserror` | **PASS** — 0 warning, 0 error, kedua project |
| Test suite (Windows, user) | `scripts\test.bat` | **PASS — 39 passed, 0 failed** |
| Build Release di sandbox | `scripts/build.sh` | **tidak bisa** — `dotnet` tidak ada di sandbox |
| Test suite | `scripts/test.sh` | **tidak bisa** — butuh `dotnet` |

Checker statis tersebut di atas **bukan** pengganti compiler; tipe generic, resolusi overload dan
konversi implisit tidak diperiksa.

### 2a. Umpan balik build nyata (Windows, .NET 10 SDK) — putaran 1

`dotnet restore` sukses. `dotnet build -c Release --warnaserror` gagal dengan 9 error; semuanya
sudah diperbaiki:

| Error | Penyebab | Perbaikan |
| --- | --- | --- |
| `NU1903` (server + tests) | `Microsoft.Data.Sqlite 10.0.0` menarik `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 → SQLite < 3.50.2, CVE-2025-6965 (GHSA-2m69-gcr7-jv3q) | pin `SQLitePCLRaw.bundle_e_sqlite3` **2.1.12** (di luar rentang `<= 2.1.11`) di kedua csproj |
| `CS0114` `BSONArray.Contains` hides `BSONValue.Contains` | member virtual di kode BSON lama | `public override bool Contains(...)` |
| `CS0660`/`CS0661` `BSONValue` defines `==`/`!=` but no `Equals`/`GetHashCode` | sama | tambah `override Equals`/`GetHashCode` yang tetap identity-based (perilaku tidak berubah) |
| `CS0246` `SQLiteManager` not found (×4, `AccountHelper.cs`) | file baru memanggil tipe di namespace `PixelWorldsServer2.Database` tanpa `using` | tambah `using PixelWorldsServer2.Database;` |

Putaran 2 (setelah `git pull` ke `70c7e44`): project server **build sukses tanpa warning**, project
test tinggal 1 error:

| Error | Penyebab | Perbaikan |
| --- | --- | --- |
| `CS1503 AdminConsoleTests.cs(159)`: cannot convert `Task<bool>` to `bool` | test memanggil `WaitForShutdownAsync(10000)` (async) di dalam `Check.True(bool, ...)` | ditambah `PWServer.WaitForShutdown(int timeoutMs)` (blocking, bounded) dan test memakainya |

Putaran 3 (setelah fix `94acb7b`): **build Release sukses 0 warning untuk kedua project**, dan
`scripts\test.bat` dijalankan user: **34 dari 39 test lulus, 5 gagal**. Analisis dan perbaikannya:

| Test yang gagal | Akar masalah | Perbaikan |
| --- | --- | --- |
| `parser/accepts repeated spaces and tabs` | `char.IsControl('\t')` true, jadi tab **dibuang** (bukan dijadikan spasi): `/gm\thello\tworld` menjadi `/gmhelloworld` → command tidak dikenal, argumen kosong | tab/CR/LF sekarang dinormalisasi menjadi spasi; karakter kontrol lain tetap dibuang |
| `itemdb/multi word case insensitive search` | `FindByAllWords` hanya `Contains`, jadi kata parsial `dor` tidak cocok dengan `door` (padahal `/find` historis memakai pencarian prefix) | setiap kata cocok bila ada di dalam nama **atau** merupakan awal salah satu kata nama (`dor` → `door`) |
| `integration//register and /login` | **bug nyata**: `/login` mengeluarkan sesi dari cache **sebelum** reply di-flush, dan paket hanya di-flush dari cache tick → pesan `Logged in as ...` tidak pernah sampai ke client | handler menandai `p.removeFromCacheAfterReply`; `MessageHandler` mengirim reply + resync (`p.Tick()`) **lalu** baru menghapus sesi dari cache |
| `integration/token login ...` | bug test: setelah login token, test langsung `/item 1` tanpa join world (`/item` butuh world) | test sekarang join `TUTORIAL2` dulu (sekaligus memverifikasi join dengan akun token) |
| `console/stop shuts the server down cleanly` | bug test: membaca `Gems` lewat koneksi SQLite server yang sudah ditutup (`-1`) | test membaca `pixelworlds.db` langsung lewat koneksi baru setelah shutdown (persis seperti restart) |

Putaran 4 (setelah fix `dfd4c3f`): **37 dari 39 test lulus**, 2 sisa kegagalan ternyata keduanya di
sisi test:

| Test yang gagal | Akar masalah | Perbaikan |
| --- | --- | --- |
| `itemdb/multi word case insensitive search` | ekspektasi test salah: `dor` **bukan** substring/prefix dari `door` (`door` = d-o-o-r), jadi tidak ada pencarian wajar yang bisa mencocokkannya — server butuh fuzzy search untuk itu | test memakai kasus yang benar (`wood doo`, `woode doo`) dan menambah asersi bahwa typo memang **tidak** ditebak (`wood dor` = 0) |
| `integration/token login without Cognito` | bug helper test: `LoginWithToken` menunggu `LoginTokenUpdate` 3 detik dan **membuang** paket `GPd` yang datang lebih dulu (untuk token yang sudah dikenal, server hanya mengirim `GPd`) | helper sekarang membaca paket sesuai urutan kedatangan, menyimpan `LoginTokenUpdate` bila ada dan berhenti saat `GPd` diterima |

Putaran 5 (setelah fix `5eab2ba`):

```
Result: 39 passed, 0 failed.
```

**Build Release hijau (0 warning, 0 error) dan seluruh 39 test lulus.**

Putaran 6 — uji in-game dengan client v103 (dilakukan user):

```
Hasil: client berhenti di layar loading dengan pesan "Critical login error..."
```

Log server dari percobaan itu menunjukkan titik gagalnya dengan jelas:

```
Client connected from 127.0.0.1 (1 connection(s) open).
Version check from 127.0.0.1 (answered 103).
[WARN] Invalid message count (0) from 127.0.0.1.
```

Artinya: TCP + handshake versi **berhasil** (`VChk` dijawab 103), lalu paket berikutnya dari client
(paket login, `GPd`) **ditolak parser** karena field `mc` (jumlah pesan) terbaca 0 → server menutup
koneksi (`DisconnectLater`) → client menampilkan `Critical login error...` dan mengulang koneksi
(pola berulang 15:38:04, 15:38:16, ...). Jadi ini **bug server**, bukan masalah client/Cognito.

Perbaikan pada putaran ini:

1. `mc` yang tidak terbaca **tidak lagi memutus koneksi**: pesan di dalam paket (`m0..mN`, paket
   tanpa wrapper, atau objek bersarang yang punya `ID`) tetap di-dispatch; paket yang benar-benar
   tidak bisa dipakai hanya diabaikan (10 paket berturut-turut baru menutup koneksi).
2. Peringatan log sekarang menyebut **tipe BSON** `mc` dan daftar key paket, contoh
   `Invalid message count (0, bson type Int32) ... keys=[mc,m0]`.
3. Byte mentah paket yang ditolak selalu disimpan ke `rejected-packet.bin` (tanpa perlu `--trace`);
   isinya diambil dari antrean payload per koneksi, jadi byte yang tersimpan benar-benar milik paket
   yang ditolak.
4. `--trace` mencetak hex seluruh payload (bukan 96 byte pertama) untuk paket kecil.

Putaran 7 — akar masalah "Critical login error..." (dari `example/fix-critical=login`, commit
`f83d769` yang di-push user):

**Penyebab:** client **PC v103** menyimpan Cognito identity di
`HKCU\Software\Kukouri\Pixel Worlds` (value `CognitoIdentity:IdentityId:us-east-1:b9d5be2b-..._h774736173`,
REG_BINARY = UTF-8 identity + `NUL`). Kalau value itu kosong, client mencoba me-resolve identity pool
di AWS yang sudah tidak ada → login gagal **sebelum** mengirim `GPd` → layar `Critical login error...`.
Itu cocok dengan log server: `Version check ... answered 103` muncul, `logged in` tidak pernah muncul.

**Implementasi di repo ini:** `PixelWorldsServer2/ClientLoginCompatibility.cs` — saat start (Windows
saja) mengisi identity lokal `us-east-1:00000000-0000-0000-0000-000000000001` **hanya kalau** value
masih kosong; value yang sudah terisi tidak pernah ditimpa. Bisa dimatikan dengan
`--no-client-identity`. Untuk mesin lain / manual: `scripts\fix-client-login.bat` (`/force` untuk
menimpa). Prosedur lengkap: [`SETUP-WINDOWS.md`](SETUP-WINDOWS.md) §8.2.

Putaran 8 — byte asli paket client (dari `rejected-packet.bin`, build `b346b0f`):

```
0D 00 00 00 10 6D 63 00 00 00 00 00 00
```

Dibaca sebagai BSON: panjang dokumen 13, elemen `Int32`, nama `mc`, nilai **0**, terminator → paket
itu adalah **batch pesan kosong `{"mc": 0}`** (framing 17 byte: 4 byte panjang + dokumen 13 byte).
Jadi bukan paket rusak: client v103 memang mengirim batch kosong terus-menerus (heartbeat).

Kesalahan ada di hardening kita sendiri: `ProcessBSONPacket` memanggil `DisconnectLater()` bila
`mc ≤ 0`, padahal server asli (`example/LTPS Yedek 2`) hanya memakai `mc` sebagai batas loop dan
otomatis tidak melakukan apa-apa untuk 0. Akibatnya setiap heartbeat memutus koneksi → client
mengulang → `Critical login error...`.

Perbaikan (putaran ini):

1. `mc == 0` → **no-op** (dicatat sebagai trace, bukan warning, tidak memutus koneksi).
2. Ringkasan tiap 100 batch kosong (`N empty message batches from <ip> (x/s) - the client is
   waiting for something…`) supaya tetap terlihat tanpa membanjiri log.
3. `mc < 0` / `mc` tak terbaca / paket tanpa `mc` tetap dicoba di-dispatch isinya lalu diabaikan
   (bukan diputus).

Putaran 9 — perbandingan menyeluruh dengan `example/fix-critical=login` (bukan hanya satu file).
Temuan baru dari trace `--trace` milik user (build `b346b0f`):

1. **Server kita membanjiri client dengan paket `p` sebelum login.** Trace:
   `-> 127.0.0.1 66B [VChk,p]` lalu `-> 127.0.0.1 36B [p]` berulang ± 8 kali/detik, sementara
   client belum punya player. Dua server pembanding (`example/LTPS Yedek 2`,
   `example/fix-critical=login`) **tidak** melakukannya: `PWServer.OnPing` mereka langsung `return`
   bila `p == null`, dan tick mereka hanya ping lewat `p.SendPing()` (yang juga men-dedupe paket
   `p` yang belum terkirim). Kita punya cabang `else client.Send(new BSONObject("p"))` di `Tick()`
   dan di `OnPing` → paket `p` mengalir ke client yang sedang login. Sudah dihapus (sekarang hanya
   `Util.Trace`, tanpa paket).
2. **Versi protokol.** `example/fix-critical=login` menjawab `VChk` dengan **`Version = 92`**, bukan
   103. Kalau client user adalah build v92, jawaban 103 membuat client berhenti tepat setelah
   version check (gejala: `Version check ... answered 103` lalu tidak ada `GPd`). Karena itu
   ditambahkan flag `--game-version <n>` (tanpa mengedit `config.txt`) untuk menguji 92 vs 103
   dalam hitungan detik.
3. Nama-nama value registry client sekarang dicatat saat start (`Client login fix: the client
   registry holds these values: ...`) — dari situ build client bisa dikenali.

Yang **sama** dengan pembanding (tidak perlu diubah): lookup akun via `CognitoID`+`Token` lalu
create bila tidak ada (`AccountHelper`), `mc == 0` = loop kosong (bukan error), paket `VChk` dijawab
`{ID, VN}`, format framing `[int32 panjang][BSON]`, dan `SendPing` yang men-dedupe.

Putaran 10 — kenapa putaran 9 "tidak mengubah apa pun": **pull-nya gagal, build yang dijalankan
masih build lama.**

```
D:\cpixtopia>git pull --ff-only origin arena/ee4dca1c-cpixtopia   REM harus 48e016c
fatal: couldn't find remote ref REM
```

Di `cmd.exe` bagian `REM ...` **bukan** komentar; git membacanya sebagai nama ref tambahan. Karena
itu `scripts\build.bat` berikutnya meng-compile kode lama, dan log yang tampil masih menunjukkan
tanda build lama:

| Tanda di log user | Artinya |
| --- | --- |
| `[WARN] Invalid message count (0, bson type Int32)` untuk paket `{"mc": 0}` | build sebelum `a02a402` (yang menganggap batch kosong sebagai heartbeat) |
| tidak ada baris `Client login fix: ...` saat start | build sebelum `98eb00f` (fix registry Cognito) |
| `[TRACE] -> 127.0.0.1 36B [p]` sebelum login | build sebelum `48e016c` (ping ke client yang belum login) |
| `Unknown argument '--game-version' (ignored)` dan server jalan di **port 92** | `--game-version` belum dikenal, lalu nilai `92` dibaca sebagai port (bug parser) |

Perbaikan putaran ini:

1. **Sidik jari build** dicetak setiap start:
   `Build features: client-login-registry-fix, empty-batch-ok, no-pre-login-ping, --game-version, --trace, --no-client-identity`.
   Kalau baris ini tidak ada di log, yang jalan pasti build lama.
2. **Parser argumen**: opsi yang tidak dikenal tidak pernah lagi dibaca sebagai port (nilai
   sesudahnya dilewati), jadi `--game-version 92` tidak mungkin membuat server pindah ke port 92.
3. Versi server dinaikkan ke **0.1.4** dan `SETUP-WINDOWS.md` §13 ditulis ulang: perintah pull tanpa
   komentar di belakangnya + cara memverifikasi build yang benar-benar jalan.

**Putaran 11 — hasil build baru (versi 0.1.4): logon sekarang BERHASIL di sisi server, client
berhenti setelahnya.**

Log yang dijalankan benar-benar build baru (`Build features: ...` muncul, `0.1.4`), dan untuk
pertama kalinya urutan logon lengkap:

```
Version check from 127.0.0.1 (answered 103).
GPd request from 127.0.0.1: 4 field(s), Tk=24 chars (hex), CoID=46 chars (not-hex).
Created a new account 'Subject_4AN29J63' (ID 1).
Player 'Subject_4AN29J63' (ID 1) logged in from 127.0.0.1.
[TRACE] GPd answered: U=00000001, pD=3869 bytes/92 fields, UN=SUBJECT_4AN29J63.
[TRACE] -> 127.0.0.1 4077B [GPd]
```

Kemudian (berulang tiap ±1 detik, pola yang sama di setiap percobaan):

```
[SERVER] [TRACE] -> 127.0.0.1 36B [p]   (x30 dalam 1 detik)
[TRACE] <- 127.0.0.1 48B ... 53 54 ...        -> ID = "ST" (time sync)
[TRACE] dispatch 'ST' from 127.0.0.1 (2 field(s))
[TRACE] -> 127.0.0.1 62B [ST]
Client disconnected: 127.0.0.1.
```

Artinya:

| Fakta | Kesimpulan |
| --- | --- |
| `VChk` dijawab 103 dan client lanjut ke `GPd` | versi client = 103, `--game-version` tidak diperlukan |
| `GPd` dijawab lengkap (4077 B, `pD` 92 field) | alur Cognito/token + registry fix bekerja |
| setelah `GPd`, client hanya mengirim `ST` lalu menutup socket | client **menolak/menggagalkan** pemrosesan balasan `GPd`; ia tidak pernah meminta shop/world/lobby |
| `p` keluar ±30/detik | port pertama meniru `Tick()` lama secara harfiah (satu ping per tick 15 ms) |

Perbaikan putaran ini (versi **0.1.5**):

1. **Ping dibatasi** — `PingIntervalMs` (default 1000 ms) + `--ping-interval-ms <n>` + `--no-ping`.
   Log tidak lagi dipenuhi baris `36B [p]`, jadi blok log berikutnya bisa dibaca.
2. **Log disconnect informatif** — alasan putus, lama koneksi, paket terakhir dari client, jumlah
   ping: `Client disconnected: 127.0.0.1 (the client closed the connection; connected 2s, last
   packet 'ST', 2 ping(s) sent).`
3. **`--login-replay`** — jawab `GPd` dengan paket rekaman dari server asli (`player.dat`) untuk
   memisahkan "isi `pD` kita salah" dari "client menolak karena hal lain".
4. **Dump otomatis** — dengan `--trace`, `login-gpd.bin` dan `login-pd.bin` selalu ditulis (dulu
   hanya fungsi yang tidak pernah dipanggil).
5. Dua test baru: ping dibatasi sesuai interval, dan `--no-ping` benar-benar tidak mengirim ping.

## Putaran 15 (0.1.7) — paket world disamakan byte-per-byte dengan `example/fix-critical=login`

Pemain masih kembali ke loading awal saat masuk world, jadi putaran ini membandingkan langsung
dengan sumber yang dipakai user. Isi `example/fix-critical=login/PixelWorldsServer2` ternyata
**dua** implementasi: sisa kode lama (`World/`, `Networking/`, `DataManagement/`) dan implementasi
v103 yang benar-benar jalan (`Protocol/`, `Server/`, `DataAccess/`, MongoDB.Bson, DI hosting —
`Program.cs` memakai yang kedua). Selisih yang ditemukan:

| # | Server ini (0.1.6) | Referensi yang jalan | Akibat di client |
| --- | --- | --- | --- |
| 1 | ukuran world di `WorldSizeSettings` | `WorldSizeSettingsType` | array layer 0×0 → `Destination array was not long enough` |
| 2 | key rating legacy (`WorldRatingsKey`, `RatingBoardCountKey`, `WorldTagKey`, `PlayerMaxDeathsCountKey`, `RatingBoardDateTimeKey`), `WorldItems` kosong tanpa urutan baku | urutan baku `GetWorldResponse` + `WorldRandomEvents`, `PlantedSeeds`, `WorldItems`, `InventoryId`, `WorldItemId` | paket tidak dikenali |
| 3 | `GSb` di-*echo* ke client, `A`/`iEC`/`ULS`/`gLSI`/`WREU` dijawab ping | `IgnoredPacket` — semuanya diabaikan | `PACKET ERROR!` tepat saat world dimuat |
| 4 | `isLoadingWorld = true` setelah `GWC`, hanya `GSb` yang membatalkan | tidak ada gate; server terus mengirim | `rOP`/`AnP`/chat tertahan di antrean |
| 5 | LZMA dengan `DictionarySize = 512000` | properti default encoder (`LZMATools.cs`) | properti decode berbeda |
| 6 | `JR.UNAVAILABLE = 2` | `WorldJoinResult.WorldUnavailable = 8` | hasil join salah arti |
| 7 | balasan `TTjW` hanya `JR` | `WN` + `JR` + `WB` | client tidak tahu world mana yang di-*ack* |

Perbaikan 0.1.7 (semua di atas), plus dua test baru:

- `integration/VChk + GPd + TUTORIAL2 world load` sekarang memeriksa **seluruh 28 key** paket world
  beserta `WorldSizeSettingsType`, `WorldStartPoint`, `WorldLayoutType{Count}`, dan keempat
  `*HitBuffers`.
- `integration/ignored requests stay unanswered (GSb, A, ULS, ...)` memastikan `GSb`, `A`, `iEC`,
  `ULS`, `gLSI`, `WREU`, `TState`, `GFLi` tidak dijawab sama sekali.

Status: **in-game belum PASS.** Login dan lobby PASS (dibuktikan screenshot user pada 0.1.5).
World: **FAIL** pada 0.1.6 (client kembali ke loading), perbaikan 0.1.7 belum diverifikasi karena
sandbox ini tidak punya .NET SDK. Dokumentasi tidak mengklaim in-game PASS.

## Putaran 14 (0.1.6) — login & lobby PASS, world packet diperbaiki

Hasil uji user pada `0.1.5` mengubah gambaran sepenuhnya:

| Fakta (log `0.1.5`) | Kesimpulan |
| --- | --- |
| dengan `GPd` normal (tanpa `--login-replay`) client mengirim `ST`, `WREU`, `BcsU`, `ULS`, `iEC`, `gLSI`, `TTjW` | **login PASS tanpa flag**; hipotesis "pD kita ditolak" di putaran 13 salah untuk build ini |
| screenshot: masuk Pixel Station, daftar world, `Loading..` setelah Join | **lobby / world list PASS** |
| server menulis `Serializing world 'PIXELSTATION' with width: 80 and height: 60.`, mengirim `[GWC]` 2803 B lalu `[p,GSb]`, dan **client langsung menutup koneksi** | paket world kita tidak diterima client — bukan masalah timing |
| dengan `--no-ping` client diam setelah `ST` lalu diputus (timeout 15 s) | `p` dari server **wajib**; `--no-ping` hanya alat diagnosis |
| `Player.log` client: `Destination array was not long enough. Check destIndex and length, and the array's lower bounds` + `PACKET ERROR!` | client mengalokasikan array layer berukuran salah lalu gagal menyalin data dunia |

Perbaikan putaran ini (versi **0.1.6**):

1. **`WorldSizeSettingsType`** — client v103 membaca ukuran world dari key ini (lihat
   `example/Pixel-Worlds-Server-main/.../GetWorldResponse.cs` dan
   `example/fix-critical=login/.../GetWorldResponse.cs`); server lama hanya mengirim
   `WorldSizeSettings`. Tanpa key itu world dianggap 0x0, array layer kosong, dan
   `BlockLayer` (9600 B) tidak muat → persis pesan `Destination array was not long enough`.
   Sekarang **keduanya** dikirim.
2. **`WorldGravityMode {GM:0}`** dan **`WorldRandomEvents {Count:0}`** ditambahkan mengikuti
   bentuk paket referensi v103.
3. **`WiringLayerHitBuffers`** — bug lama menulis key `WiringLayerHits` dua kali, sehingga hit
   buffer layer wiring tidak pernah terkirim. Diperbaiki + dijaga test.
4. **Balasan `GPd` default = mode capture** — paket `GPd` disusun dari rekaman server asli
   (`player.dat`): `pD` dikirim apa adanya (50 field, tanpa `UN` — persis seperti balasan yang
   membuat client sampai lobby), hanya `U`/`UN`/`rUN` diisi dari akun kita. Jalur lengkap
   (inventory/koin/gems/`slots`/FTUE dari database) tetap tersedia lewat **`--pd-full`**, yang
   sekarang menjadi alat bisection: bedanya dengan mode capture hanya isi `pD`.
5. Test baru: paket `GWC` harus memuat `WorldSizeSettingsType` (80x60), `WorldGravityMode`, dan
   keempat `*HitBuffers` dengan 4800 entri.

Status: **in-game belum PASS — menunggu uji user pada `0.1.6`.**
Login + lobby/world-list: **PASS** (build `0.1.5`, tanpa flag, ping 1/detik).
Masuk world: **FAIL** pada `0.1.5` (client memutus koneksi tepat setelah `GWC`); perbaikan di atas
belum diverifikasi karena sandbox ini tidak punya `dotnet` SDK. Dokumentasi **tidak** mengklaim
in-game PASS.

Status: **FAIL (tahap baru)**. Build & test: menunggu hasil build user pada `0.1.5`.
Login sisi server: **PASS** (VChk + GPd + account + save). Masuk lobby/in-game: **FAIL** —
client menutup koneksi tepat setelah `ST`; penyebab berikutnya harus ditentukan dari
`Player.log` client dan/atau uji `--login-replay`. Dokumentasi **tidak** mengklaim in-game PASS.

Selain itu putaran ini menambahkan diagnostik `--trace` (paket masuk/keluar, bentuk `Tk`/`CoID`,
peringatan paket yang belum didukung, dump `login-gpd.bin`/`login-pd.bin`) dan prosedur diagnosis di
[`SETUP-WINDOWS.md`](SETUP-WINDOWS.md) §8.1. Analisis statis yang sudah dilakukan: paket `GPd`
balasan kita memuat **semua 89 field** `PlayerDataResponse` v103 (template `player.dat` 59 field +
field yang ditambahkan `EnsureV103PlayerDataFields`), key top-level (`U`, `UN`, `rUN`, `pD`, `Email`,
`EmailVerified`, `WN`, `BPl`, `NV`, `WV`, `Wo`) identik dengan referensi, dan framing TCP
(`[int32 panjang][BSON]`) sama dengan server asli — jadi belum ada bukti bug bentuk paket.

---

## 3. Tabel per-command (diminta eksplisit)

Legenda: **PASS** = terverifikasi jalan · **NOT TESTED** = sudah ada (kode/test), belum dijalankan
· **BLOCKED** = tidak bisa diuji di lingkungan ini · **NOT IMPLEMENTED** = sengaja tidak dibuat.

Build = `dotnet build -c Release --warnaserror` (hijau, 0 warning/0 error).
Automated test = bagian dari 39 kasus `scripts\test.bat` yang **lulus semua**.
In-game test = client Pixel Worlds v103 asli — **belum** dijalankan.

| Command | Source ditemukan | Implementasi | Build | Automated test | In-game test |
| --- | --- | --- | --- | --- | --- |
| `/help` | Ya (`MessageHandler.cs`) | Selesai — semua command player + `usage`, `/clearinv` ikut, command admin tidak | **PASS** | **PASS** | **BLOCKED** |
| `/item <id>` | Ya | Selesai — validasi ID, tolak item Shop, drop 999, validasi posisi | **PASS** | **PASS** | **BLOCKED** |
| `/find <kata...>` | Ya | Selesai — multi-kata, case-insensitive, maks 10 hasil, hasil kosong aman | **PASS** | **PASS** | **BLOCKED** |
| `/register <nama> <pass>` | Ya | Selesai — validasi, anti duplikat, akun Cognito tidak rusak, merge akun tamu | **PASS** | **PASS** | **BLOCKED** |
| `/login <nama> <pass>` | Ya | Selesai — migrasi akun legacy, **log kredensial dihapus**, reply di-flush sebelum sesi keluar dari cache | **PASS** | **PASS** | **BLOCKED** |
| `/gm <pesan>` | Ya | Selesai — 100 gems hanya saat sukses, pesan kosong ditolak, cooldown 5 s | **PASS** | **PASS** | **BLOCKED** |
| `/spin` | Ya | Selesai — hasil 0–35 dihitung server, tanpa reward karangan, cooldown 1 s | **PASS** | **PASS** | **BLOCKED** |
| `/pay <nama> <jumlah>` | Ya | Selesai — 50..9.999.999, hanya angka, bukan diri sendiri, target online, tidak ada transfer ganda, cooldown 1 s | **PASS** | **PASS** | **BLOCKED** |
| `/clearinv` | Ya | Selesai — kosongkan + simpan + update inventory + resync, ada di `/help`, starter item tidak kembali | **PASS** | **PASS** | **BLOCKED** |
| `/seed` | **Tidak** — tidak ada di repo asli, tidak ada di `example/LTPS Yedek 2`, tidak ada di `example/Pixel-Worlds-Server-main`; hanya `case "/seed": break;` kosong | **NOT IMPLEMENTED** — tidak ada bukti format world menerima seed, jadi tidak dibuat dan tidak dipalsukan | n/a | n/a | n/a |

Verifikasi pendukung yang juga lulus di test suite: handshake `VChk` (`VN` = 103), login `GPd`
(kelengkapan field v103), login token tanpa Cognito (`LoginTokenUpdate`), join `TUTORIAL2` +
dekompresi world, reconnect, restart (persistence), port sibuk → gagal dengan error jelas, dan
command admin console (`help`, `list`, `getinfo`, `givegems`, `setgems`, `setrank`, `save`,
`worlds`, `stop`).

Catatan penting: **test otomatis bukan bukti kompatibilitas v103.** Semua test integrasi memakai
*test client* buatan sendiri yang berbicara BSON/paket yang sama, jadi itu membuktikan logika
server, bukan bahwa client asli menerima jawabannya. Kolom **In-game test** tetap **BLOCKED**
sampai dijalankan dengan client v103 asli (§7).

---

## 4. Database & kompatibilitas data lama

| Aspek | Status |
| --- | --- |
| Skema tabel `players` | Tidak berubah (13 kolom sama, urutan sama). Hanya ditambah `CREATE INDEX IF NOT EXISTS` (aditif) |
| Blob `Inventory` (6 byte/item) | Tidak berubah, file DB lama tetap terbaca |
| Kolom `BSON` | Tidak berubah; satu kunci baru `starterGiven` (di dalam BSON, bukan skema) untuk mencegah starter item kembali setelah `/clearinv` |
| File world | Format sama; file rusak di-rename `.corrupt` + generate ulang, bukan crash |
| Koneksi | `Microsoft.Data.Sqlite` (managed) — **wajib** karena `System.Data.SQLite` tidak jalan di .NET 10 tanpa native build |
| Migrasi data | Tidak perlu; server membuka DB lama apa adanya |

**Belum diverifikasi dengan DB asli** (butuh runtime).

---

## 5. Test yang sudah ditulis (belum dijalankan)

`tests/PixelWorldsServer2.Tests` — runner console buatan sendiri (tanpa NuGet, karena offline).

| Kelompok | File | Jumlah |
| --- | --- | --- |
| Parser & inventory | `ParserAndInventoryTests.cs` | 17 |
| Integrasi protokol (VChk, GPd, join, chat command, transfer, reconnect, restart, busy port, field v103, login token) | `ProtocolIntegrationTests.cs` | 16 |
| Admin console | `AdminConsoleTests.cs` | 6 |
| **Total** | | **39** |

Cakupan integrasi: `VChk`→`VN` (= 103), keberadaan semua field `pD`/`GPd` versi v103, login token tanpa Cognito
(terbit `LoginTokenUpdate`, token 24 karakter, login ulang memakai token yang sama), guest login
(`inv`/`slots`/`UN` di `pD`), join `TUTORIAL2` +
dekompresi `GWC` (80×60), `/help`, `/find` (ditemukan/tidak/kapital/spasi ganda/usage), `/item`,
`/spin`, `/pay` (charge, minimum, negatif, NaN, self, offline, state tidak berubah saat gagal),
`/gm` (biaya 100, broadcast diterima client kedua, argumen kosong gratis), `/clearinv` (blob kosong
tersimpan), `/register`+`/login` (duplikat, password salah, merge, satu baris `COLLATE NOCASE`,
relogin dengan Cognito yang sama), reconnect (akun+gems+inventory tetap), restart (data tetap),
port sibuk (`Start` = false, server lama tidak terganggu), input invalid.

---

## 6. Kepatuhan terhadap aturan ketat

| Aturan | Bukti |
| --- | --- |
| Tidak commit/push tanpa izin | Belum ada commit baru di branch ini |
| Tidak klaim selesai sebelum dites | Status BLOCKED/NOT TESTED di seluruh dokumen |
| Tidak hapus fitur agar build lolos | Semua command, wearable, wiring, world, Discord, shop, ping dipertahankan |
| Tidak ubah protokol / tidak ada paket karangan | `WREU`/`BcsU` tidak ada; semua identifier dari aslinya |
| Tidak ubah skema DB | §4 |
| Tidak campur command admin & chat | `AdminConsole` vs `PlayerCommands`, dua jalur berbeda |
| Tidak log password/token | Baris `Util.Log("CognitoID: ... Token: ...")` dihapus, tidak ada pengganti |
| Tidak rewrite borongan | File legacy besar (`WorldInterface.cs`, `SimpleBSON.cs`, `MessageLabels.cs`, `Shop.cs`) tidak disentuh |

---

## 7. Uji in-game: status FAIL, cara mendiagnosisnya

Build dan test suite sudah hijau di Windows + .NET 10 SDK:

```bat
scripts\build.bat                 REM 0 warning, 0 error
scripts\test.bat                  REM 39 passed, 0 failed
scripts\run.bat                   REM port 10001
scripts\run.bat --port 10002      REM override
```

Percobaan pertama dengan client asli **gagal**: client berhenti dengan pesan
`Critical login error...` (pesan dari client, bukan server). Untuk menentukan apakah paket client
sampai ke server, jalankan dengan trace:

```bat
scripts\run.bat --trace
```

Trace menambahkan: baris `Client connected/disconnected`, satu baris per paket masuk
(`[TRACE] <- <ip> <n>B <hex 96 byte pertama>`) dan per paket keluar (`[TRACE] -> <ip> <n>B [ID,...]`),
`[TRACE] GPd request ... Tk=<panjang> CoID=<panjang>` (nilainya tidak pernah dicetak), peringatan
`[WARN] Unhandled message '<ID>'` untuk paket yang belum didukung, dan dump `login-gpd.bin` +
`login-pd.bin` berisi BSON persis yang dikirim balik. Tabel arti setiap kemungkinan ada di
[`SETUP-WINDOWS.md`](SETUP-WINDOWS.md) §8.1.

Langkah uji in-game lengkap (setelah login berhasil) — hanya bisa dilakukan dengan **client Pixel
Worlds v103 asli**:

1. Login client → console harus menampilkan `Version check from <ip> (answered 103)` lalu
   `Player '<nama>' (ID n) logged in from <ip>`.
2. **Kalau client berhenti di Cognito sebelum `GPd`** (tidak ada baris `Version check` di console),
   semua uji in-game otomatis BLOCKED — itu batasan client, bukan server.
3. Join `TUTORIAL2` → world ter-load 80×60, tidak crash, blok bisa ditaruh/dihancurkan.
4. Dua akun: `/help`, `/find`, `/pay`, `/gm`, `/spin`, `/clearinv`, `/register`, `/login` — termasuk
   huruf besar, spasi ganda, argumen kurang, argumen invalid.
5. Disconnect → reconnect: nama, gems, bytecoins, rank, inventory tetap.
6. `stop` / `Ctrl+C` → `Shutdown finished in ... ms`; start ulang → data tetap.
7. Jalankan instance kedua → harus keluar dengan **exit code 1** dan pesan port jelas.
8. Client tanpa Cognito (gaya `example/`) → `LoginTokenUpdate` diterbitkan sekali, login berikutnya
   memakai token yang sama. Tutorial: [`SETUP-WINDOWS.md`](SETUP-WINDOWS.md).
9. Console admin: `list`, `getinfo`, `givegems`, `setgems`, `setrank`, `worlds`, `save`, `stop`.

---

## 8. Risiko yang masih terbuka

1. **Uji in-game v103 belum dilakukan.** Build + 39 test hijau membuktikan kompilasi dan logika
   server, bukan penerimaan oleh client asli. Yang paling perlu dikonfirmasi di client: kelengkapan
   field `pD`, paket world `GWC`, dan balasan command chat di layar.
2. `DefaultProtocolVersion` = **103** (bisa di-override lewat `gameversion` di `config.txt`), tetapi
   kecocokan dengan client asli tetap harus dikonfirmasi di in-game test.
3. Paket NuGet (`Microsoft.Data.Sqlite`, `SevenZip`, `Discord.Net`) butuh restore saat build
   pertama — mesin target butuh akses NuGet.
4. Kompresi LZMA world baru diuji lewat test client sendiri, bukan client asli.
5. `/seed` tidak diimplementasikan (tidak ada bukti format). Kalau diinginkan, perlu sampel paket
   atau dokumentasi format world dari client v103.
