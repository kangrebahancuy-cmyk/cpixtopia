# Laporan akhir — Pixel Worlds server v103 (.NET 10)

Terakhir diperbarui: putaran 16.

## 1. Ringkasan satu paragraf

Server di repo ini sekarang **memakai seluruh implementasi v103 dari
[`example/fix-critical=login`](../example/fix-critical=login)** — folder `Protocol/`, `Server/`,
`DataAccess/`, `Data/`, `appsettings.json`, `log4net.config`, `Program.cs`, dan `.csproj` disalin apa
adanya. Satu-satunya kode yang **dibuang** dari source itu adalah auto login: pemanggilan
`ClientLoginCompatibility.EnsureLocalClientIdentity(...)` di `Program.cs` beserta berkasnya, karena
itu menulis Cognito identity ke registry client (memaksa client masuk ke satu akun tetap).
Skrip build/run/test, `config.txt`, dokumentasi, dan test suite tetap milik repo ini.

## 2. Mengapa arahnya berubah (riwayat singkat)

| Putaran | Pendekatan | Hasil |
| --- | --- | --- |
| 1–15 | port bertahap dari kode lama (`World/`, `Networking/`, `DataManagement/`) dengan tambalan per bug | login dan lobby **PASS**, tapi client tetap kembali ke loading saat masuk world |
| 16 | pakai utuh implementasi v103 yang benar-benar dijalankan oleh `example/fix-critical=login` | source yang sama dengan build yang jalan di client user; selisih tinggal konfigurasi, bukan protokol |

Akar masalah yang ditemukan di putaran 15 dan menjadi alasan perpindahan:

1. `example/fix-critical=login` berisi **dua** implementasi; `Program.cs`-nya menjalankan yang v103
   (`Protocol/`, `Server/`, `DataAccess/`), sedangkan port kita memakai yang lama.
2. Bentuk paket world berbeda (`WorldSizeSettings` vs `WorldSizeSettingsType`, key rating legacy,
   urutan key, enum layout).
3. `GSb` (scoreboard) di-*echo* balik oleh port lama, sedangkan source v103 mengabaikannya
   (`IgnoredPacket`).
4. Port lama menahan paket setelah `GWC` (`isLoadingWorld`) sehingga `rOP`/`AnP` tidak pernah keluar.

## 3. Status per persyaratan

| Persyaratan | Status | Bukti / catatan |
| --- | --- | --- |
| Port ke .NET 10 | **PASS** | seluruh proyek `net10.0` (source v103 sudah net10.0) |
| Kompatibel dengan client v103 | **PASS (protokol)** | source yang sama dengan build yang dipakai user; `VChk` → `VN = 103` |
| Pakai seluruh kode dari `example/fix-critical=login` | **PASS** | 150+ berkas disalin; beda hanya `ClientLoginCompatibility` yang dibuang sesuai permintaan |
| Tanpa auto login ke akun dev/admin | **PASS** | berkas `ClientLoginCompatibility.cs` dihapus, pemanggilannya diganti komentar di `Program.cs` |
| Fitur repo dipertahankan | **PASS** | admin console (fitur sama), `config.txt` (port), `scripts/*`, `docs/*`, test suite |
| Tutorial setup Windows lengkap | **PASS** | [`SETUP-WINDOWS.md`](SETUP-WINDOWS.md) ditulis ulang untuk arsitektur ini |
| Build Release tanpa warning | **BELUM DIVERIFIKASI di sandbox** | sandbox tidak punya .NET SDK; source v103 + perubahan kecil (hapus 1 pemanggilan, 1 properti tambahan) |
| Test suite | **BELUM DIVERIFIKASI di sandbox** | 11 test ditulis ulang untuk protokol v103, harus dijalankan di Windows |
| Uji in-game dengan client asli | **BELUM DIVERIFIKASI** | butuh client + build di mesin user |

## 4. Yang bisa diverifikasi di sandbox ini

| Pemeriksaan | Hasil |
| --- | --- |
| `diff -rq example/fix-critical=login/PixelWorldsServer2 PixelWorldsServer2` | **3 perbedaan saja**: `ClientLoginCompatibility.cs` (tidak ada), `Program.cs` (pemanggilan auto login diganti komentar), `Server/ServerHostedService.cs` (`"Loaded {} worlds"` → `"Loaded {0} worlds"` supaya nilai world-nya benar-benar tercetak) |
| Semua berkas source v103 tersalin (jumlah & isi) | 159 berkas disalin; sisa 145 `.cs` di `PixelWorldsServer2/` vs 146 di source (1 = `ClientLoginCompatibility.cs`, dihapus) + `Data/`, `appsettings.json`, `log4net.config` |
| Kode lama repo (`BsonHelper`, `ServerConfig`, `AdminConsole` lama, `EventManager` lama, `PlayerCommands`) | dihapus; tidak ada referensi yang tertinggal |
| Referensi ke `ClientLoginCompatibility` | 0 (berkas dihapus, pemanggilan diganti komentar) |
| Pemeriksaan sintaks C# (tree-sitter) untuk berkas yang saya ubah/tulis | 0 masalah |
| Konsistensi docs ↔ kode (perintah console, path data, nama log) | dicocokkan manual dengan `AdminConsole.cs`, `DataAccess/Database.cs`, `log4net.config` |

## 5. Isi repo setelah putaran 16

| Berkas/folder | Isi |
| --- | --- |
| `PixelWorldsServer2/Protocol|Server|DataAccess|Data/` | implementasi v103 (dari `example/fix-critical=login`) |
| `PixelWorldsServer2/Networking|World|Player|Database|Kernys.Bson/`, `DiscordBot.cs` | kode lama yang ikut source v103, tidak dipakai jalur v103 |
| `PixelWorldsServer2/Program.cs` | host + DI + log4net + `config.txt` (port) — **tanpa** auto identity |
| `config.txt` / `config.example.txt` | hanya `port|10001` (satu-satunya nilai yang dibaca server v103) |
| `PixelWorldsServer2/appsettings.json` | `Database.DataPath = SaveData` |
| `scripts/build|run|test.bat|.sh` | build/run/test; `run` tidak lagi mengirim `--root` |
| `scripts/fix-client-login.bat` | seed Cognito identity **manual** (pengganti auto login) |
| `tests/PixelWorldsServer2.Tests/` | 11 test protokol v103: `ServerHarness` (host sungguhan di port bebas), `TestClient` (TCP + BSON), runner tanpa framework |
| `docs/` | laporan ini, `SETUP-WINDOWS.md`, `MIGRATION-v103.md` |

## 6. Test suite (ditulis ulang)

| Test | Yang diperiksa |
| --- | --- |
| `VChk answers protocol 103` | `VN = 103`, ID dipertahankan |
| `GPd creates an account and sends the player data` | akun baru `SUBJECT_…`, key `ID/U/UN/rUN/pD/Email/EmailVerified/WN/BPl/NV/WV/Wo`, isi `pD` (`gems`, `slots`, `inv`, `tutorialState`) |
| `GPd with the handed out token reuses the account` | restart server + token → akun yang sama |
| `TTjW answers WN + JR + WB` | join result `Ok` (0) dan world name di-echo |
| `Gw sends the compressed v103 world` | 28 key paket world, `WorldSizeSettingsType` 80×60, layer 2 byte/tile, 4 hit buffer 4800 entri, `Collectables.Count`, `WorldStartPoint`, `WorldGravityMode.GM` |
| `MWli reports the world player count` | `Ct = 1` setelah masuk world |
| `ignored requests stay unanswered` | `GSb`, `A`, `iEC`, `ULS`, `gLSI`, `WREU`, `TState`, `GFLi` tidak dijawab |
| `ST is answered with the server time` | `STime` + `SSlp` |
| `p is echoed as p` | ping dijawab `p` |
| `rOP adds the player to the world` | `rOP` dijawab |
| `players and worlds are stored as JSON files` | `SaveData/Players/*.json`, `SaveData/Worlds/PIXELSTATION.json` |

Menjalankan: `scripts\test.bat` (Windows) / `scripts/test.sh`. Filter nama: `scripts\test.bat Gw`.

## 7. Risiko yang masih terbuka

| Risiko | Dampak | Mitigasi |
| --- | --- | --- |
| Build belum pernah dijalankan di sandbox (tidak ada .NET SDK) | kesalahan kompilasi hanya akan terlihat di mesin user | perubahan kode minimal (hapus 1 pemanggilan + 1 properti), sisanya source yang sudah terbukti build |
| `-warnaserror` di `scripts\build.bat` | kalau ada warning NuGet audit baru, build berhenti | paket dicek terhadap GitHub Advisory DB dari sandbox: hanya `Newtonsoft.Json 13.0.4` yang punya advisory (GHSA-5crpcr9r3c-p9vr / GHSA-8rfx-6mr3-5jh3, DoS akibat JSON bertingkat sangat dalam) dan **belum ada versi perbaikan**; dipakai hanya untuk membaca `Data/wearable-animation-storage.json` milik sendiri, jadi risikonya diterima. `log4net` 3.6.0 sudah versi patch, paket lain tidak terdampak. |
| Client tanpa identity Cognito | `Critical login error...` sebelum kirim `GPd` | jalankan `scripts\fix-client-login.bat` manual (didokumentasikan di §8.1) |
| Admin console dari source v103 membaca `Console.ReadLine` | kalau server dijalankan sebagai service tanpa stdin, console tidur (tidak fatal) | dokumentasi 24/7 memakai Task Scheduler dengan jendela; console tidak dipakai |
| Command chat in-game tidak ada | `/help`, `/item`, dst. hilang dibanding port lama | sesuai permintaan "pakai seluruh kode source v103"; administrasi lewat admin console |

## 8. Langkah uji yang diminta dari user

```bat
git pull
scripts\build.bat
scripts\test.bat
scripts\run.bat
```

Lalu buka client v103, login, dan masuk **Pixel Station**. Kalau masih ada masalah, kirim:

1. output `scripts\build.bat` (kalau gagal),
2. output `scripts\test.bat` (kalau ada FAIL),
3. 40 baris terakhir console server atau `logs\logfile.txt`,
4. 60 baris terakhir `%USERPROFILE%\AppData\LocalLow\Kukouri\Pixel Worlds\Player.log`.
