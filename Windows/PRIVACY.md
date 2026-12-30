# MC Download Manager for Windows — Privacy Policy

Last updated: 30 December 2026. Applies to MC Download Manager for Windows (the Windows port published at https://github.com/miasimbilir/mc-download-manager), version 2.2.1 and later. Where versions differ, this is said below.

**In short:** the app has no account, no analytics, no telemetry and no advertising. Everything it stores stays on your computer. It connects only to the addresses you download from, to GitHub (for its own updates and for the video tools), and to the browser extension on your own computer.

## What the app stores, and where

All files are in your user profile, in `%APPDATA%\MC Download Manager` (a portable copy started with its own data folder keeps them there instead). Nothing is sent anywhere from these files.

| File | What it holds | How long |
|---|---|---|
| `downloads.json` | The download list: each download's address, file name, save folder, size, progress, state and dates, and the request details the browser handed over with it (cookies, `Referer`, `User-Agent`, `Authorization` if any), which are needed to resume the download. | Cookies and sign-in headers: until the download finishes or is removed (from 2.2.3; in 2.2.1–2.2.2 until it is removed). Everything else: until you remove the download from the list ("Remove from List", the Delete key, or "Clear" for finished ones). |
| `cookies\` | The browser cookies of each download that came with them (one file per download, used by yt-dlp for videos), temporary copies made while yt-dlp runs, and cookies you choose to import from a `cookies.txt` file (Settings ▸ Video). | A download's file: until the download finishes or is removed from the list (in 2.2.1–2.2.2: until it is removed). Temporary copies: deleted when yt-dlp ends. Imported cookies: until you press "Clear" in Settings ▸ Video. |
| `settings.json` | Your settings: folders, connection count, speed limit, theme, sites you leave to the browser, which browser extensions have connected and their version. | Until you change them or uninstall. |
| `bin\` | The video tools (yt-dlp, FFmpeg, deno) if you allowed the app to download them. | Until you uninstall. |

Downloaded files go to the folder you choose. The app marks them as downloaded from the internet (the Windows "Mark of the Web", with the download address), as browsers do.

The app also writes these Windows registry entries under your own user (`HKEY_CURRENT_USER`): a "Start with Windows" entry if you turn that on, and the registration that lets the browser extensions start the app (native messaging host). Uninstalling removes them.

## Browser extension and local bridge

The browser extension sends downloads to the app over a local connection on your own computer (`127.0.0.1`, port 48213). This connection does not accept connections from other computers. The extension sends the download address, the file name, and the cookies, `Referer` and `User-Agent` your browser would itself send for that download, so that downloads that need you to be signed in still work. Downloads from sites you choose to "leave to the browser" are not handed over.

## Clipboard

If clipboard watching is on (Settings ▸ General), the app looks at text you copy, only to notice a download link and offer to download it. Clipboard content is not stored and not sent anywhere. You can turn this off at any time.

## Network connections the app makes

- **The addresses you download from**, including the redirects they lead to. Cookies and sign-in headers are sent only to the site they came from, never to another site a redirect leads to. Google Drive share links are fetched from Google's download server.
- **Video downloads** run yt-dlp, which connects to the video site (for example YouTube) and to the addresses that site gives it.
- **Update check:** at start and from time to time the app asks the GitHub API (`api.github.com`) for the list of this project's releases. The request contains only the app name and version (in the `User-Agent`). If you choose to install an update, the installer is downloaded from GitHub and its checksum is verified. Update checks can be turned off in Settings.
- **Video tools:** when you allow it, yt-dlp, FFmpeg and deno are downloaded from their official GitHub release pages and verified with their published checksums. From 2.2.3, before a video download the app asks GitHub (`github.com/yt-dlp/yt-dlp/releases/latest`) at most every 12 hours (from 2.2.5, after a check that failed, again after 15 minutes at the earliest) whether a newer yt-dlp exists, and installs it the same way; this can be turned off in Settings ▸ Video.

GitHub, Google and the sites you download from receive your IP address and the ordinary request information any download sends; their own privacy policies apply to that. The app sends no data about you or your use of it to the authors.

## Deleting your data

Remove downloads from the list to delete their stored details. To delete everything, uninstall the app and delete the folder `%APPDATA%\MC Download Manager`.

## Changes and contact

Changes to this policy are made in this file; its history is public on GitHub. Questions: https://github.com/miasimbilir/mc-download-manager/issues

---

# MC Download Manager (Windows) — Gizlilik Politikası

Son güncelleme: 30 Aralık 2026. MC Download Manager'ın Windows sürümü (https://github.com/miasimbilir/mc-download-manager) için geçerlidir, 2.2.1 ve sonrası. Sürümler arasındaki farklar aşağıda belirtilmiştir.

**Kısaca:** Programda hesap, kullanım istatistiği, telemetri ya da reklam yoktur. Sakladığı her şey bilgisayarınızda kalır. Yalnız indirdiğiniz adreslere, GitHub'a (kendi güncellemeleri ve video araçları için) ve kendi bilgisayarınızdaki tarayıcı eklentisine bağlanır.

## Neyi, nerede saklar?

Bütün dosyalar `%APPDATA%\MC Download Manager` klasöründedir. Bu dosyalardan hiçbir yere bir şey gönderilmez.

- `downloads.json`: indirme listesi. Her indirmenin adresi, dosya adı, kayıt klasörü, boyutu, ilerlemesi, durumu, tarihleri ve tarayıcının indirmeyle birlikte verdiği bilgiler (çerezler, `Referer`, `User-Agent`, varsa `Authorization`). Bunlar indirmeyi sürdürebilmek için gerekir. Çerezler ve oturum bilgileri indirme bitene ya da listeden kaldırılana kadar (2.2.1–2.2.2'de kaldırılana kadar), geri kalanı indirmeyi listeden kaldırana kadar saklanır.
- `cookies\`: her indirmenin tarayıcıdan gelen çerezleri (indirme bitene ya da listeden kaldırılana kadar; 2.2.1–2.2.2'de kaldırılana kadar), yt-dlp çalışırken yapılan geçici kopyalar (yt-dlp bitince silinir) ve Ayarlar ▸ Video'dan içe aktardığınız `cookies.txt` çerezleri (oradaki "Temizle" ile silinene kadar).
- `settings.json`: ayarlarınız. Değiştirene ya da programı kaldırana kadar durur.
- `bin\`: izin verdiyseniz yt-dlp, FFmpeg ve deno. Programı kaldırana kadar durur.

Program ayrıca kendi kullanıcınızın kayıt defterine (`HKEY_CURRENT_USER`) "Windows ile başlat" açıksa bir başlangıç kaydı ve tarayıcı eklentilerinin programı açabilmesi için gereken kaydı yazar. Kaldırınca silinir.

## Tarayıcı eklentisi ve yerel köprü

Eklenti indirmeleri programa yalnız sizin bilgisayarınızdaki yerel bağlantıyla (`127.0.0.1`, 48213 numaralı port) iletir; başka bilgisayarlardan bağlantı kabul edilmez. Eklenti indirme adresini, dosya adını ve tarayıcınızın o indirme için zaten göndereceği çerezleri, `Referer` ve `User-Agent` bilgisini iletir; böylece oturum açmanızı gerektiren indirmeler de çalışır.

## Pano

Pano izleme açıksa (Ayarlar ▸ Genel), program kopyaladığınız metne yalnız bir indirme bağlantısı olup olmadığını anlamak için bakar. Pano içeriği saklanmaz, hiçbir yere gönderilmez. Bu özelliği istediğiniz an kapatabilirsiniz.

## Programın yaptığı bağlantılar

- İndirdiğiniz adresler ve yönlendirdikleri adresler. Çerezler ve oturum bilgileri yalnız geldikleri siteye gönderilir, yönlendirilen başka bir siteye gönderilmez.
- Video indirmelerinde yt-dlp video sitesine bağlanır.
- Güncelleme denetimi: Program GitHub'dan (`api.github.com`) bu projenin sürüm listesini ister. İstekte yalnız program adı ve sürümü bulunur. Ayarlardan kapatılabilir.
- İzin verdiğinizde video araçları resmî GitHub sayfalarından indirilir ve sağlama toplamıyla denetlenir. 2.2.3'ten itibaren program, video indirmeden önce en çok 12 saatte bir (2.2.5'ten itibaren, denetim başarısız olduysa en erken 15 dakika sonra yeniden) GitHub'a (`github.com/yt-dlp/yt-dlp/releases/latest`) yeni bir yt-dlp olup olmadığını sorar ve varsa aynı yolla kurar; Ayarlar ▸ Video'dan kapatılabilir.

GitHub, Google ve indirdiğiniz siteler, her indirmede olduğu gibi IP adresinizi ve olağan istek bilgilerini görür; bunlar için o sitelerin kendi gizlilik politikaları geçerlidir. Program, sizinle ya da kullanımınızla ilgili hiçbir bilgiyi geliştiricilere göndermez.

## Verilerinizi silmek

Bir indirmenin bilgilerini silmek için onu listeden kaldırın. Hepsini silmek için programı kaldırıp `%APPDATA%\MC Download Manager` klasörünü silin.

## Değişiklikler ve iletişim

Bu politikadaki değişiklikler bu dosyada yapılır; geçmişi GitHub'da açıktır. Sorular: https://github.com/miasimbilir/mc-download-manager/issues
