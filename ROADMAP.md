# Zeus Proxy — Yol Haritası (Roadmap)

> Hazırlanma: 25 Kasım 2026 · Son güncelleme: Aşama 1 (1.1-1.9) tamamlandı, Zeus 0.3.26
> Kaynaklar: Silviozas (oyun içi panelleri, haber metni ve oyun klasörüne koyduğu panel görselleri — sitesinde komut listesi yok), kulo proxy kaynak kodu (`reference/kulo`), melon proxy (`reference/melon`), [Serhatz/gtproxy](https://github.com/Serhatz/gtproxy/blob/main/forai/04-ozellikler.md), [FladyGT/flux](https://github.com/FladyGT/flux), [FakeModz/proxygt](https://github.com/FakeModz/proxygt).

## Nasıl okunur

- Maddeler **kolaydan zora** sıralı. Her aşama bir öncekinin altyapısını kullanır; sırayla gitmek en az iş demek.
- Her madde: **komut**, **ne yapar**, **nasıl yapılır** (teknik özet), **zorluk**, **ban riski** ve varsa **not**.
- **Zorluk:** ⭐ birkaç saat · ⭐⭐ yarım gün · ⭐⭐⭐ 1-2 gün · ⭐⭐⭐⭐ birkaç gün · ⭐⭐⭐⭐⭐ bir hafta ve üzeri.
- **Ban riski:** 🟢 yok (sadece senin ekranında, sunucuya bir şey gitmez) · 🟡 düşük (oyuncunun da elle yapabildiği şeyi hızlandırır) · 🟠 orta (insanın yapamayacağı hız veya otomasyon) · 🔴 yüksek (Growtopia'nın aktif olarak yakaladığı türden).
- **❓ SORU** işaretli maddeler: eklenip eklenmeyeceğine senin karar vermen gereken, benim gereksiz veya riskli bulduğum özellikler. Yanlarına nedenini yazdım.
- En altta **eklemeyeceğim** özellikler ve nedenleri var.

---

## Aşama 0 — Zeus'ta zaten olanlar ✅

| Özellik | Durum |
|---|---|
| Reme / QQ, gerçek/sahte rulet işareti `[REAL]` / `[FAKE]`, anında sonuç | ✅ |
| Ping etiketi (Growtopia ölçeğinde renkler) | ✅ |
| Anti Gravity, sınırsız zoom, tutorial engelleme | ✅ |
| `/pathfinding` (Shift + tık ışınlanma, harita, X Y) | ✅ |
| `/gates` kapı renklendirme | ✅ |
| `/daw`, `/cd`, `/dd` anında kilit bırakma | ✅ |
| `/wrench` sol/sağ tık Pull · Kick · Ban | ✅ |
| `/warp`, `/back`, `/relog`, `/status`, `/pos`, `/fav` | ✅ |
| `/proxy`, `/options`, `/news` (banner'lı), `/keep` | ✅ |
| Girişte UID ve bakiye, masaüstü konsolda canlı olay akışı ve sohbet | ✅ |
| Lisans sistemi, tek exe, düşük gecikmeli aktarım (~0,15 ms) | ✅ |

---

## Aşama 1 — Çok kolay: sadece bilgi gösteren komutlar

Sunucuya hiçbir şey gönderilmez; Zeus'un zaten okuduğu verilerden (envanter, items.dat, harita, oyuncu listesi) cevap verir. Hepsi 🟢.

| # | Komut | Ne yapar | Nasıl | Zorluk | Not |
|---|---|---|---|---|---|
| 1.1 ✅ | `/balance` (`/bal`) | Anlık WL/DL/BGL bakiyesini ve toplam WL karşılığını yazar | Girişteki bakiye kodu zaten var; envanter güncellemelerini (paket 13) de izleyip anlık tutmak | ⭐ | Girişte gösterilen bakiye bugün sonradan güncellenmiyor; bu da düzelir |
| 1.2 ✅ | `/find <isim>` | Eşya adı arar; ID, nadirlik (rarity), türü gösterir | items.dat zaten okunuyor; rarity alanını okuyup listelemek | ⭐ | Silviozas yeniliği: "Display rarity in /find" |
| 1.3 ❌ | `/inventory` (`/inv`) | Envanterdeki eşyaları ad · ID · adet olarak listeler | Envanter paketi (9) zaten okunuyor | ⭐ | ❌ Kaldırıldı (karar: 25.11.2026); envanter takibi /balance için arka planda sürüyor |
| 1.4 ✅ | `/game <miktar>` (`/tax`) | Casino vergi hesabı: bahis × 2 − %10 vergi, kalan ödeme | Saf hesap; vergi oranı `/tax 5` gibi ayarlanabilir | ⭐ | kulo'da var. Casino için faydalı |
| 1.5 ✅ | `/calc <ifade>` | Hesap makinesi (ör. `/calc 37*95`) | Basit ifade çözücü | ⭐ | |
| 1.6 ✅ | `/players` | Dünyadaki oyuncuları netID ve isimle listeler | OnSpawn/OnRemove zaten izleniyor | ⭐ | `/pull isim` gibi komutların da temeli |
| 1.7 ✅ | `/world` | Dünya bilgisi: boyut, kilit sahibi, kilit türü, oyuncu sayısı | Harita verisinden | ⭐⭐ | kulo'da "world options" paneli |
| 1.8 ❌ | `/re` | Son yazılan Zeus komutunu tekrarlar | Son komutu saklamak | ⭐ | ❌ Kaldırıldı (karar: 25.11.2026) |
| 1.9 ✅ | `/exit` | Dünyadan çıkıp ana menüye döner | `action|quit_to_exit` | ⭐ | 🟡 normal oyun davranışı |
| 1.10 ❌ | `/rndm` | Rastgele 4-7 harfli bir dünyaya gider | `/warp` altyapısı | ⭐ | ❌ Eklenmeyecek (karar: 25.11.2026) |
| 1.11 ❌ | `/timer <sn>` | Geri sayım, bitince uyarı | Zamanlayıcı altyapısı var | ⭐ | ❌ Eklenmeyecek (karar: 25.11.2026) |
| 1.12 ❌ | Ping alarmı | Ping belli bir değeri aşınca uyarır (`/pingalert 300`) | Ping zaten ölçülüyor | ⭐ | ❌ Eklenmeyecek (karar: 25.11.2026) |

---

## Aşama 2 — Kolay: tek veya birkaç paketle yapılan işlemler

| # | Komut | Ne yapar | Nasıl | Zorluk | Risk | Not |
|---|---|---|---|---|---|---|
| 2.1 ✅ | Fast Drop | Eşya bırakırken adet penceresi açılmadan bırakır (ayarlı adet veya tamamı) | `/daw`'daki diyalogsuz bırakma motoru hazır; normal bırakmaya uygulamak | ⭐ | 🟡 | Herkeste var; `/options`'a eklenir |
| 2.2 | Fast Trash | Çöpe atarken onay penceresini atlar | Aynı motor, `trash` diyaloğu | ⭐ | 🟡 | ⚠️ Yanlışlıkla değerli eşya atma riski var: kilitler için hariç tutma eklenir |
| 2.3 | `/db <miktar>` | Doğrudan BGL bırakır | `/dd` motoru | ⭐ | 🟡 | `/dd` zaten BGL atabiliyor; ❓ **SORU:** ayrı komut ister misin? |
| 2.4 ✅ | `/pull`, `/kick`, `/ban <isim>` | İsimle oyuncu çek/at/yasakla (isim kısaltması da olur) | İsim → netID (oyuncu listesi), sonra wrench'teki popup cevabı | ⭐⭐ | 🟡 | Dünya sahibi araçları |
| 2.5 | `/pullall`, `/kickall`, `/banall` | Dünyadaki herkesi çek/at/yasakla (arkadaşlar ve beyaz liste hariç) | 2.4'ün döngüsü, paketler arası küçük bekleme | ⭐⭐ | 🟠 | ❓ **SORU:** toplu ban yanlış kullanılırsa tehlikeli; onay penceresiyle mi olsun? |
| 2.6 | `/door <id>` | Aynı dünyaya belirli kapı ID'siyle girer | `join_request` + kapı ID | ⭐ | 🟡 | |
| 2.7 | Kayıtlı dünyalar | `/save`, `/list` ile dünya kaydet ve listeden git | `/fav` genişletmesi, panelden tek tık | ⭐⭐ | 🟢 | |
| 2.8 | Gizle seçenekleri | Seviye uyarılarını ve gereksiz sistem mesajlarını gizler | Gelen mesaj filtresi | ⭐ | 🟢 | Silviozas "hidden mods" benzeri |
| 2.9 | Yerel görünüm | `/hidename`, `/hideclothes`: oyuncu isimlerini ve kıyafetlerini sadece senin ekranında gizler | OnSpawn / kıyafet paketlerini istemcide değiştirmek | ⭐⭐ | 🟢 | ❓ **SORU:** casino ya da ekran görüntüsü için mi lazım? |
| 2.10 | `/nick`, `/skin` (yerel) | Kendi ismini ve ten rengini sadece kendi ekranında değiştirir | OnNameChanged / ten paketi | ⭐ | 🟢 | ❓ **SORU:** sadece görsel; gereksiz bulabilirsin |
| 2.11 | Unvan görünümü | `/legend`, `/mentor`, `/g4g`, `/maxlevel` unvanlarını **sadece kendi ekranında** gösterir | OnCountryState / unvan paketleri | ⭐ | 🟢 | ❓ **SORU:** kulo'da var ama işlevsiz bir süs; eklensin mi? |
| 2.12 | `/flag <ülke>` | Bayrağını değiştirir | Ülke paketi | ⭐ | 🟠 | ❓ **SORU:** Silviozas'ın "Country Changer"ı. Herkesin gördüğü bayrağı değiştirdiği için sunucu tarafında iz bırakır; risk var |
| 2.14 ❌ | `/chat` | Klasik arayüz (eski sade HUD, üstte uzun sohbet) | Sunucunun özellik bayrakları + `save.dat` sohbet konumu | ⭐⭐⭐ | 🟢 | ❌ Bırakıldı (karar: 25.11.2026). Bayraklarla HUD gizlenebiliyordu ama sol çubuk, sohbet sekmeleri ve kapalı başlayan sohbet çözülemedi; kod kaldırıldı |
| 2.15 ✅ | `/autoaccess` | Biri seni bir kilide yetkili eklediğinde erişimi otomatik kabul eder (açılıp kapanır, /options'ta) | "wants to add you to a" mesajında: kendini wrench'le + acceptlock + acceptaccess tek seferde; pencereler gizli | ⭐ | 🟡 | Kullanıcı isteği (25.11.2026) |
| 2.16 ✅ | Son sayı | Oyuncu isminin sağında çevirdiği son rulet sayısı (sadece senin ekranında, /options'ta) | OnNameChanged | ⭐ | 🟢 | Kullanıcı isteği (25.11.2026) |
| 2.17 ✅ | `/me` modu | `/me` tek başına açar/kapatır; açıkken her mesaj /me ile gider | Giden sohbeti yeniden yazma | ⭐ | 🟢 | Kullanıcı isteği (25.11.2026) |
| 2.13 | `/spam` | İki mesajı belirli aralıkla dönüşümlü gönderir | Zamanlayıcı | ⭐ | 🟠 | ❓ **SORU:** sohbet spam'i susturma ve ban sebebi; önermiyorum |

---

## Aşama 3 — Orta: panelli ve sürekli çalışan özellikler

| # | Özellik | Ne yapar | Nasıl | Zorluk | Risk | Not |
|---|---|---|---|---|---|---|
| 3.1 | **Fast Vend** (`/vend` paneli) | Silviozas'taki gibi: restock, kilitleri çekme, eşya çekme, hızlı alım (ayarlı adet), "alabildiğin kadar al" | Vending Machine diyaloglarını yakalayıp cevapları otomatik göndermek (`/daw`'daki tek tur mantığı) | ⭐⭐⭐ | 🟡 | Silviozas'ın en çok kullanılan paneli; senin attığın ekran görüntüsündeki her seçenek |
| 3.2 ✅ | **Growscan** (`/scan`, `/gs`) — yerdeki eşyalar | Dünyadaki blokların, arka planların ve yerdeki eşyaların sayımı; arama | Harita zaten çözülüyor; yerdeki eşya listesini de okumak | ⭐⭐⭐ | 🟢 | Silviozas'ın "Free Growscan"ı. Sunucuya bir şey gitmez; gerçek Growscan eşyası gerekmez |
| 3.3 ✅ | **Vend Finder** (`/find` paneli, **Zeus ağı**) | Girdiğin dünyalardaki vend'leri ve fiyatlarını kaydeder; eşya arayınca en ucuzunu ve dünyasını gösterir, tek tıkla gider | Harita + vend tile verisi → yerel dosya | ⭐⭐⭐ | 🟢 | Serhatz'da var; ticaret için çok faydalı |
| 3.4 ✅ | `/pfind <eşya>`, `/pvend`, `/tpto <oyuncu>` | Dünyadaki bir eşyaya, vend'e veya oyuncuya pathfinding ile gider | Pathfinding hazır; hedefi bulmak yeterli | ⭐⭐ | 🟠 | Silviozas yeniliği. Pathfinding ile aynı ban riski |
| 3.5 ✅ | Casino host araçları (`/host` paneli) | `/pos1`, `/pos2` (iki oyuncu yeri), `/win1`, `/win2` (kazanana ışınlan), bırakılan kilitleri oyuncu bazında sayma, kazanana otomatik vergi hesabı | Bırakma mesajları + pathfinding + 1.4 | ⭐⭐⭐ | 🟠 | kulo'nun "auto host"u |
| 3.6 | Otomatik pull/ban | Dünyaya giren herkesi (veya listedekileri) otomatik çek/yasakla; yasaklı kelime yazanı banla | OnSpawn + 2.4 | ⭐⭐ | 🟠 | ❓ **SORU:** dünyanı korumak için faydalı ama yanlış ayarlanırsa herkesi banlar |
| 3.7 ✅ | **Hotkeys** (`/hotkeys`, her tuş ve fare tuşu) | Klavye kısayoluyla komut çalıştırma (ör. F1 = `/daw`) | Masaüstündeki fare kancasının klavye karşılığı + ayar paneli | ⭐⭐⭐ | 🟡 | Silviozas'ta panel olarak var |
| 3.8 | Hesap kontrolü (`/check`) | Seviye, gem, dünya, envanter değeri, ticareti yapılamayan eşyalar | Giriş ve envanter paketleri | ⭐⭐ | 🟢 | Silviozas'ın "Check Account" sekmesi |
| 3.9 ✅ | Geçmişler (`/logs`, `/droplog`, `/spinlog`) | `/spinstats` (rulet istatistiği), `/drophistory` (bırakma ve toplama geçmişi) | Konsol akışındaki olayları kaydetmek | ⭐⭐ | 🟢 | Casino için faydalı |
| 3.10 | Auto Collect | Yakındaki yerdeki eşyaları otomatik toplar (menzil 1-10) | Toplama paketi (11) | ⭐⭐⭐ | 🟠 | ❓ **SORU:** ban riski orta; bazı proxy'lerde var |
| 3.11 | Sandık görüntüleme (`/chest`) | Storage Box içeriğini açmadan gösterir | Tile ek verisi | ⭐⭐ | 🟢 | |
| 3.12 | Kilit bilgisi (`/locked`) | Dünyadaki kilitlerin sahipleri ve erişim listesi | Harita tile ek verisi | ⭐⭐ | 🟢 | |
| 3.13 | Paket kaydı (`/record`) | Bütün paketleri dosyaya kaydeder (geliştirme için) | Telemetri altyapısı var | ⭐ | 🟢 | Benim hata ayıklamam için faydalı; kullanıcıya gizli olabilir |
| 3.14 | `/split` | Bilinmiyor (Silviozas yeniliği) | — | ? | ? | ❓ **SORU:** Silviozas'ta ne yaptığını biliyor musun? Kilitleri iki kişiye bölüştürme olabilir |
| 3.15 | `/switch` | Bilinmiyor (Silviozas yeniliği) | — | ? | ? | ❓ **SORU:** hesap değiştirme olabilir; biliyor musun? |
| 3.16 | `/clothes` | Kayıtlı kıyafet setleri arasında tek komutla geçiş (Silviozas yeniliği) | Giyme paketleri | ⭐⭐ | 🟡 | ❓ **SORU:** kullanır mısın? |

---

## Aşama 4 — Zor: büyük sistemler

| # | Özellik | Ne yapar | Nasıl | Zorluk | Risk | Not |
|---|---|---|---|---|---|---|
| 4.1 ✅ | **Telefonla BGL çevirme** (`/change`) | 100 DL'yi Telephone üzerinden BGL'ye çevirir, hızlı | Telefon diyaloglarını otomatik cevaplamak | ⭐⭐⭐ | 🟡 | Silviozas: "Faster Telephone BGL" |
| 4.2 | **Render World** | Dünyanın tam resmini PNG olarak çıkarır | Oyunun doku dosyalarını (RTTEX) okuyup haritayı çizmek; banner için yazdığım RTTEX kodu temel olur | ⭐⭐⭐⭐ | 🟢 | Silviozas panelinde var |
| 4.3 | **AutoSurg** | Ameliyat mini oyununu otomatik çözer | Ameliyat diyaloglarını çözüp en iyi aleti seçen bir karar motoru | ⭐⭐⭐⭐⭐ | 🔴 | ❓ **SORU:** Silviozas bunu ayrı ve en pahalı paket (32 BGL) olarak satıyor. Otomasyon olduğu için ban riski yüksek. Eklensin mi? |
| 4.4 | **Mobil proxy** (Android / iOS) | Telefondan Zeus'a bağlanma | Bilgisayarda çalışan bir SOCKS5 sunucusu ve mobil giriş akışı | ⭐⭐⭐⭐⭐ | 🟡 | ❓ **SORU:** Silviozas'ta BETA. Arkadaşların telefondan oynuyor mu? |
| 4.5 | **VDS relay modu** | Zeus'u uzak bir sunucu üzerinden bağlama | Zeus ile Growtopia arasına küçük bir aktarıcı | ⭐⭐⭐⭐ | 🟡 | ❓ **SORU:** daha önce konuştuk; önce ölçüm yapılması gerekiyor, ping kazancı belirsiz |
| 4.6 | `/dropall` | Ticareti yapılabilen her şeyi bırakır (onaylı) | `/daw` motoru, bütün envanter | ⭐⭐ | 🟡 | ❓ **SORU:** tehlikeli bir komut; gerçekten lazım mı? |
| 4.7 | Autofarm | Blok kırma ve ekme otomasyonu | Sürekli vuruş ve yerleştirme paketleri | ⭐⭐⭐⭐⭐ | 🔴 | ❓ **SORU:** açık bot kullanımı, ban riski çok yüksek; önermiyorum |
| 4.8 | Ghost / Speed | Başkalarına hareket etmiyor görünmek, hızlı yürüme | Hareket paketlerini değiştirmek | ⭐⭐⭐ | 🔴 | ❓ **SORU:** Silviozas'ta `/speed` var. Hile olarak yakalanıyor; önermiyorum |

---

## Eklemeyeceğim özellikler

Diğer proxy'lerde gördüm ama Zeus'a eklemeyeceğim:

| Özellik | Nerede | Neden |
|---|---|---|
| Rulet "trick" diyalogları (reme/qeme trick, type trick), "visual spin", sahte rulet | kulo, flux | Casino'da karşı tarafı kandırmaya yarıyor; Zeus'un `[REAL]`/`[FAKE]` işaretinin tam tersi |
| Sahte görsel eşya (`/give`, "fake dirt", "WL troll") | kulo, Serhatz, flux | Envanter ve dünya görüntüsüyle insanları kandırmak için kullanılıyor |
| Captcha çözücü, AAP atlatma, login spoofer | proxygt, Silviozas | Growtopia'nın hesap güvenliğini ve bot korumasını aşmak; hem başkalarının hesapları için tehlikeli hem de bunu yapmam |
| Safe Vault atlatma, ücretsiz Extract-O-Snap | flux, Silviozas | Oyunun eşya güvenliğini veya ödemeli özelliklerini istismar ediyor |
| Wrench ile oyuncu öldürme, `/legal` (malpractice silme) | proxygt, flux | Oyun açıklarını istismar ediyor; başka oyunculara zarar veriyor |
| Moderatör gelince dünyadan kaçma | flux, kulo | Moderasyondan kaçmak için |
| UID'den isim ve dünya bulma (`/resolve`), oyuncu takibi | proxygt, Serhatz | Başka oyuncuların nerede olduğunu izlemek; mahremiyet sorunu |

---

## Önerilen sıra

1. **Hemen:** Aşama 1'in ❓ olmayan maddeleri (1.1 – 1.9). Hepsi birkaç günde biter ve günlük kullanım için faydalı.
2. **Sonra:** Fast Drop / Fast Trash (2.1, 2.2), isimle pull/kick/ban (2.4), kayıtlı dünyalar (2.7).
3. **Büyük kazanç:** Fast Vend (3.1), Growscan (3.2), Vend Finder (3.3), Hotkeys (3.7). Silviozas'la aradaki en büyük fark bunlar.
4. **Casino paketi:** vergi hesabı (1.4) + host araçları (3.5) + rulet istatistiği (3.9).
5. **Aşama 4:** ❓ sorularına verdiğin cevaplara göre.

Her madde bittiğinde bu dosyada ✅ ile işaretlenir.
