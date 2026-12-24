# Laporan akhir — PixelWorldsServer2 (.NET 10, client v103)

Tanggal: 2026-12-24. Branch: `arena/ee4dca1c-cpixtopia` (belum di-commit/di-push — sesuai instruksi).

> **Baca ini dulu.** Sandbox tempat pekerjaan ini dilakukan **tidak punya .NET SDK** dan host
> `dotnet`/`nuget`/`dotnetcli.azureedge.net` **diblokir jaringan**. Artinya:
> **Release build belum pernah dijalankan, dan test suite belum pernah dijalankan.**
> Status di bawah memakai istilah PASS / FAIL / NOT IMPLEMENTED / NOT TESTED / BLOCKED secara
> jujur — tidak ada satu pun baris yang saya klaim PASS berdasarkan "sudah dibaca kodenya".

---

## 1. Status per persyaratan

| # | Permintaan | Status | Keterangan |
| --- | --- | --- | --- |
| 1 | Migrasi `netcoreapp3.1` → .NET 10, fitur tetap, Release tanpa warning | **BLOCKED** (build) | `PixelWorldsServer2.csproj` sekarang `net10.0`, semua paket diganti ke versi .NET 10 (Microsoft.Data.Sqlite). Belum di-compile |
| 2 | Protokol v103 utuh | **DONE (unverified)** | Tidak ada paket baru; semua `MsgLabels.Ident.*` dipertahankan. `VChk`→`VN` (sekarang **103**, disamakan dengan `example/Pixel-Worlds-Server-main`), `GPd`→`pD` |
| 3 | Semantik EventManager | **DONE (unverified)** | Kelas baru `Networking/Server/EventManager.cs`: antrian per player, worker terpisah, timeout, exception di-*catch*, `StopAsync` |
| 4 | Lifecycle koneksi + exit code 1 saat port sibuk | **DONE (unverified)** | `FeatherServer.Start(out error)` + `Program` mengembalikan 1; ada test "busy port" |
| 5 | Format data lama dipertahankan | **DONE (unverified)** | Skema `players` identik, blob inventory 6 byte/item, BSON player, file world biner |
| 6 | `CanFitItem` tidak mengubah inventory | **DONE (unverified)** | Cek kapasitas murni, penambahan lewat `TryAdd`/`AddResult` |
| 7 | Admin console | **DONE (unverified)** | Sebelumnya **tidak ada implementasinya** di repo (bukan dihapus, memang belum pernah ditulis). Sekarang `AdminConsole.cs` dengan 9 command |
| 8 | Startup/shutdown | **DONE (unverified)** | Urutan 6 langkah terdokumentasi di `MIGRATION-v103.md` §5; `--root`, `--port`, `config.txt` |
| 9 | Testing nyata (build, start, login v103, in-game) | **BLOCKED** | Butuh SDK + client v103 + Cognito. Tidak bisa dilakukan dari sandbox ini |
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

Status: build **terverifikasi hijau oleh user**; menunggu `scripts\test.bat` dijalankan ulang untuk
konfirmasi 39/39.

---

## 3. Tabel per-command (diminta eksplisit)

Legenda: **PASS** = terverifikasi jalan · **NOT TESTED** = sudah ada (kode/test), belum dijalankan
· **BLOCKED** = tidak mungkin diuji di lingkungan ini · **NOT IMPLEMENTED** = sengaja tidak dibuat.

| Command | Source ditemukan | Implementasi | Build | Automated test | In-game test |
| --- | --- | --- | --- | --- | --- |
| `/help` | Ya (`MessageHandler.cs`, cabang `"/help"`) | Selesai — daftar semua command player + `usage`, `/clearinv` ikut, command admin tidak | **BLOCKED** | NOT TESTED (1 kasus) | **BLOCKED** (Cognito/client v103) |
| `/item <id>` | Ya | Selesai — validasi ID, tolak item Shop, drop 999, validasi posisi | **BLOCKED** | NOT TESTED (5 kasus) | **BLOCKED** |
| `/find <kata>` | Ya | Selesai — multi-kata, case-insensitive, maks 10, hasil kosong aman | **BLOCKED** | NOT TESTED (5 kasus) | **BLOCKED** |
| `/register <nama> <pass>` | Ya | Selesai — validasi, anti duplikat, merge akun tamu, Cognito tidak rusak | **BLOCKED** | NOT TESTED (bagian dari 3 kasus) | **BLOCKED** |
| `/login <nama> <pass>` | Ya | Selesai — migrasi akun legacy, **log kredensial dihapus**, force resync | **BLOCKED** | NOT TESTED (3 kasus) | **BLOCKED** |
| `/gm <pesan>` | Ya | Selesai — biaya 100 gems hanya saat sukses, pesan kosong ditolak, cooldown 5 s | **BLOCKED** | NOT TESTED (3 kasus) | **BLOCKED** |
| `/spin` | Ya | Selesai — hasil 0–35 dihitung server, tanpa reward karangan, cooldown 1 s | **BLOCKED** | NOT TESTED (1 kasus) | **BLOCKED** |
| `/pay <nama> <jumlah>` | Ya | Selesai — 50..9.999.999, hanya angka, bukan diri sendiri, target online, anti transfer ganda, cooldown 1 s | **BLOCKED** | NOT TESTED (8 kasus) | **BLOCKED** |
| `/clearinv` | Ya | Selesai — kosongkan + simpan + update inventory + resync, muncul di `/help`, starter item tidak kembali | **BLOCKED** | NOT TESTED (2 kasus) | **BLOCKED** |
| `/seed` | **Tidak** — tidak ada di repo asli, tidak ada di `example/LTPS Yedek 2`, tidak ada di `example/Pixel-Worlds-Server-main`. Hanya `case "/seed": break;` kosong | **NOT IMPLEMENTED** — tidak ada bukti format world terima seed, jadi tidak dibuat dan tidak dipalsukan | n/a | n/a | n/a |

Catatan: **test parsing bukan bukti kompatibilitas v103.** Semua test integrasi saya memakai
*test client* buatan sendiri yang berbicara BSON/paket yang sama, jadi itu hanya membuktikan
logika server, bukan bahwa client asli menerima jawabannya.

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

## 7. Yang harus dilakukan untuk menutup status BLOCKED

Di mesin yang punya .NET 10 SDK + client Pixel Worlds v103:

```bash
./scripts/build.sh                 # harus 0 warning, 0 error
./scripts/test.sh                  # 37 test harus lulus
./scripts/run.sh                   # port 10001
./scripts/run.sh --port 10002      # override
```

1. Cek log: `Version check`, `player data`, `joined world`.
2. Login client v103 → harus lewat `VChk` dan `GPd`. **Kalau client berhenti di Cognito sebelum
   `GPd`, semua uji in-game otomatis BLOCKED** (batasan client, bukan server).
3. Join `TUTORIAL2`, cek world ter-load 80×60 dan tidak crash.
4. Dua akun: `/pay`, `/find`, `/gm`, `/spin`, `/clearinv`, `/register`, `/login`, `/help` — termasuk
   edge case: huruf besar, spasi ganda, argumen kurang, argumen invalid.
5. `Ctrl+C` → harus ada `Shutdown finished in ... ms`; start ulang → gems/inventory/rank tetap.
6. Jalankan dua instance → instance kedua harus keluar dengan **exit code 1** dan pesan port jelas.
6b. Login dengan client tanpa Cognito (gaya `example/`) → di console harus terlihat
   `LoginTokenUpdate` diterbitkan sekali, lalu login berikutnya memakai token yang sama.
   Tutorial Windows lengkap: [`SETUP-WINDOWS.md`](SETUP-WINDOWS.md).
7. Console admin: `list`, `getinfo`, `givegems`, `setgems`, `setrank`, `worlds`, `save`, `stop`.

---

## 8. Risiko yang masih terbuka

1. **Belum pernah di-compile** — kemungkinan error kompilasi (overload/konversi implisit) masih ada.
2. **Belum pernah dijalankan** — bug runtime (null, timing, deadlock) masih mungkin.
3. `DefaultProtocolVersion` sekarang **103** (bisa di-override lewat `gameversion` di
   `config.txt`), tetapi kecocokan dengan client asli tetap harus dikonfirmasi di in-game test.
4. Paket `Microsoft.Data.Sqlite` butuh restore NuGet (butuh internet di mesin target).
5. `LZMA` world compression diuji hanya lewat test client sendiri, bukan client asli.
6. `/seed` tidak diimplementasikan (tidak ada bukti format). Kalau diinginkan, perlu sampel paket
   atau dokumentasi format world dari client v103.
