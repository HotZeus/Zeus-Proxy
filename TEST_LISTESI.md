# Zeus Proxy — Oyun İçi Test Listesi (v0.3.62)

Her maddeyi oyunda dene ve kutuyu işaretle (`[ ]` → `[x]`). Sorun çıkan maddenin yanına kısaca ne olduğunu yaz, sonra Zeus'a "girdim, logu oku" de.
**Öncelik** sütunu: 🔴 hiç oyunda denenmedi (yeni) · 🟡 değişti, tekrar bakılmalı · 🟢 daha önce çalıştı, kısa kontrol yeter.

---

## 1. Açılış ve bağlantı

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🔴 | Exe simgesi | Masaüstünde, görev çubuğunda ve pencere başlığında ChatGPT ile yapılan yeni parlak altın "Z" rozeti |
| [ ] | 🟡 | Zeus'u aç, lisansla giriş yap | Konsolda "Resmi sunucu: ..." ve hata yok |
| [ ] | 🟡 | "Sunucu bilgisi alınamadı" hatası | Artık çıkmamalı (Türk Telekom adresleri atlanıyor, DNS-over-HTTPS) |
| [ ] | 🟢 | Oyuna gir | Konsolda "Proxy bağlantısı başarıyla kuruldu! Zeus Proxy v0.3.62" ve altında "Komutlar ve bilgiler için /proxy, özellik ayarları için /options yazın." |
| [ ] | 🟢 | SERVER OVERLOADED | Sunucu doluysa Zeus kendisi tekrar dener ("Sunucu dolu... (n/60)") |
| [ ] | 🔴 | Girişte haber paneli | Gazette yerine Zeus paneli; yeni ChatGPT banner'ı (Z rozeti, tapınak, şimşekler, yazı kolonların ortasında); "Yenilikler" altında sürüm ve yeni komutlar |
| [ ] | 🟢 | Ping | İsmin solunda renkli ping; oyun boyunca akıcı, ani lag yok |

## 2. Yeni: Host paneli

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🔴 | 1. oyuncunun yerinde `/pos1`, 2.'nin yerinde `/pos2` | "Pos 1 kaydedildi: X, Y"; kaydedilen karo yeşil köşeli bir çerçeveyle, ortasında **P1** / **P2** yazısıyla işaretlenir (sadece senin ekranında); yeri değiştirince işaret de taşınır. Zeus girişte bir kez daha açılmalı (Zeus ve oyun yeniden başlatılınca devreye girer) |
| [ ] | 🔴 | İki oyuncu bahis bıraksın, `/host` yaz | Her yerde yerdeki bahis ve bırakan kişi; eşitse yeşil "Bahisler eşit", değilse kırmızı fark |
| [ ] | 🔴 | `/topla` | Pos 1 → Pos 2 → başladığın yer; kilitler toplanmalı, panelde "Toplanan bahis" artmalı |
| [ ] | 🔴 | **Önemli:** `/topla` kilitleri gerçekten aldı mı? | Almadıysa haber ver (oyun ışınlanınca toplamıyor olabilir) |
| [ ] | 🔴 | Bahisleri elle toplayınca | "Toplanan bahis" yine artmalı |
| [ ] | 🔴 | `/win1` veya `/win2` | Kazananın yerine gider, vergiyi düşüp ödemeyi bırakır (ör. 4 DL → 3 DL 60 WL); toplanan sıfırlanır |
| [ ] | 🔴 | Panelde vergiyi 5 yap, Kapat | Ödeme %5'e göre hesaplanır; Zeus kapanıp açılınca da %5 kalır |
| [ ] | 🔴 | `/hosttax 10` | "Host vergisi: %10" |
| [ ] | 🔴 | Panel butonları (Pos 1/2 burası, Bahisleri topla, Kazanan, Sıfırla) | Her biri komutuyla aynı işi yapar |

## 3. Yeni: Kayıtlar

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🔴 | Biri eşya bıraksın, biri toplasın; `/droplog` | "İsim (tahmini) bıraktı / İsim aldı · adet eşya · dünya, ne kadar önce"; eşya simgesiyle; altta "tahmini" açıklaması |
| [ ] | 🔴 | Başka bir dünyaya geç, orada da drop olsun | Liste iki dünyanın kayıtlarını birlikte gösterir |
| [ ] | 🔴 | Biri rulet çevirsin; `/spinlog` | Renkli sayı, isim, dünya; Reme/QQ açıksa değerleri |
| [ ] | 🔴 | `/logs` | İki kutucuk (Drop / Collect, Son Spinler) ve kayıt sayıları; tıklayınca listeler açılır |
| [ ] | 🔴 | Masaüstü konsol | "İsim bıraktı: 5 World Lock (DUNYA)" ve "aldı" satırları |

## 4. Yeni: Fast Drop, isimle komutlar, scan, kısayollar

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🔴 | `/fastdrop` (veya /options'ta Fast Drop) | "Fast Drop: AÇIK" |
| [ ] | 🔴 | Envanterden bir eşya bırak (önce değersiz bir şeyle dene!) | Adet penceresi açılmadan tamamı bırakılır |
| [ ] | 🔴 | `/fastdrop` tekrar | Kapanır; bırakırken pencere yine açılır |
| [ ] | 🔴 | `/kick` + ismin bir kısmı (kendi dünyanda) | O oyuncu atılır; "Kick: İsim" |
| [ ] | 🔴 | `/pull` + isim, `/ban` + isim | Çekilir / yasaklanır |
| [ ] | 🔴 | Birden fazla oyuncuya uyan kısa isim | "Birden fazla oyuncu eşleşti: ..." |
| [ ] | 🔴 | `/scan` | Yerdeki eşyalar adetleriyle, en çok olan üstte; altta yerdeki kilitlerin toplamı |
| [ ] | 🔴 | `/hotkeys` | Kısayollar paneli: "Henüz kısayol yok." ve "Yeni kısayol ekle" butonu |
| [ ] | 🔴 | "Yeni kısayol ekle", sonra oyunda **Ctrl+Q**'ya bas | "Kısayol: Ctrl+Q" penceresi açılır; komuta `/scan` yaz, Kaydet |
| [ ] | 🔴 | Ctrl+Q'ya bas | `/scan` paneli açılır |
| [ ] | 🔴 | Fare yan tuşu: "Yeni kısayol ekle" → **Mouse4** (geri tuşu) → `/win1` | Mouse4'e basınca `/win1` çalışır |
| [ ] | 🔴 | Orta tuş (Mouse3), Mouse5, F1, Num5, Alt+1 gibi farklı tuşlar | Hepsi kısayol olarak atanabilir ve çalışır |
| [ ] | 🔴 | Tek harf (ör. **G**) ata | Panelde kırmızı "(sohbette de çalışır)" uyarısı; sohbete G yazınca da çalışır (beklenen) |
| [ ] | 🔴 | Tuşu basılı tut | Komut bir kez çalışır, tekrar tekrar değil |
| [ ] | 🔴 | Sol/sağ tık (tek başına) ve Shift + Sol Tık | Kısayol olarak alınmaz (oyunun ve pathfinding'in) |
| [ ] | 🔴 | Ctrl + Sol Tık / Ctrl + Sağ Tık | Kısayol olarak atanabilir |
| [ ] | 🔴 | Panelde "Kaldır: Ctrl+Q" | Kısayol silinir, tuş artık bir şey yapmaz |
| [ ] | 🔴 | Var olan kısayolu tekrar ata | Komut güncellenir (pencerede eski komut yazılı gelir) |
| [ ] | 🔴 | Zeus'u kapatıp aç | Kısayollar kalır |
| [ ] | 🔴 | Başka bir pencere öndeyken kısayol tuşu | Hiçbir şey olmaz |
| [ ] | 🔴 | Enter, Esc | Kısayol olarak alınmaz (oyunun) |
| [ ] | 🔴 | "Yeni kısayol ekle", sonra **Esc** | "Yeni kısayol ekleme iptal edildi."; sonraki tuş kısayol olmaz |

## 5. Rulet ve casino

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟢 | Gerçek spin | `[REAL]` ve anında sonuç |
| [ ] | 🟢 | Birinin sohbete sahte spin yazması | `[FAKE]` |
| [ ] | 🟢 | `/reme`, `/qq` | Spin satırına REME / QQ değeri eklenir (0 her ikisinde otomatik kazanır) |
| [ ] | 🟢 | Son sayı | İsimlerin sağında son çevrilen sayı |
| [ ] | 🟢 | `/game 2dl`, `/game 1bgl 5` | Toplam, vergi ve kazanana ödeme |

## 6. Kilitler ve bakiye

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟢 | `/balance` | WL/DL/BGL ve toplam |
| [ ] | 🟢 | `/cd 30`, `/cd 150` (DL bozarak) | Tam o kadar WL |
| [ ] | 🟢 | `/dd 250` | 2 BGL + 50 DL |
| [ ] | 🟢 | `/daw` | Bütün kilitler |
| [ ] | 🟢 | Bloğun önünde bırakma | Zeus hiçbir şey yazmaz (oyunun uyarısı yeter) |
| [ ] | 🟢 | Telefona wrench sağ tık | 100 DL → 1 BGL; pencereler görünmez |

## 7. Dünya ve oyuncular

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟢 | `/warp DUNYA`, `/back`, `/relog`, `/exit` | Doğru dünyaya gider / döner / çıkar |
| [ ] | 🟢 | `/players`, `/world` | Oyuncu listesi; dünya bilgisi ve kilit sahibi |
| [ ] | 🟡 | `/find wl` | Vend paneli, sayfalama, tıklayınca o dünyaya gider; sıralama kutuları "En Son güncellenenler üstte", "Fiyat: artan (en ucuz üstte)", "Fiyat: azalan (en pahalı üstte)" |
| [ ] | 🟢 | `/mods` | Mod varsa oyunun listesi, yoksa "Şu an tüm modlar gizlide." |
| [ ] | 🟢 | `/autoaccess` | Biri kilide ekleyince erişim kendiliğinden kabul edilir |
| [ ] | 🟢 | `/me` | Mesajlar /me ile gider; tekrar yazınca kapanır |

## 8. Hareket ve görünüm

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟡 | `/pathfinding`, Shift + Sol Tık | Seçilen karoya ışınlanır; ekranda Türkçe "Pathfinding: 5 karo. (0.12 sn)" |
| [ ] | 🟡 | Ulaşılamayan bir karoya Shift + Sol Tık | "Pathfinding başarısız: hedefe ulaşılamıyor." (artık İngilizce değil) |
| [ ] | 🟢 | `/gates` | Geçebileceğiniz kapılar yeşil, geçemeyecekleriniz kırmızı |
| [ ] | 🟢 | `/antigravity` | Yerçekimi azalır |
| [ ] | 🟢 | `/wrench` sol/sağ tık | Ayarladığın Pull/Kick/Ban |

## 9. Metinler (ChatGPT ile gözden geçirildi)

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟡 | Herhangi bir özelliği aç/kapat (`/reme`, `/ping`, `/me`, `/autoaccess`, `/gates`, `/antigravity`) | Durum hep "AÇIK" / "KAPALI" (artık "AKTİF" yok) |
| [ ] | 🟡 | Hata mesajları (ör. dünyada değilken `/players`, `/world`, `/relog`, `/exit`) | Hepsi "siz" diliyle: "bir dünyaya girin", "değilsiniz" |
| [ ] | 🟡 | `/ping` açınca | Renk aralıkları: yeşil 200 altı, sarı 200-299, turuncu 300-399, kırmızı 400+ |
| [ ] | 🟡 | `/keep` | "Ayarlarınız kalıcı olarak kaydedildi..." |
| [ ] | 🟡 | `/proxy` | Açıklamalar "açar veya kapatır" biçiminde tutarlı; Türkçe karakterler oyunda düzgün (bozuk harf yok) |
| [ ] | 🟡 | Genel | Gözüne takılan, kulağa garip gelen veya İngilizce kalmış metin varsa not al |

## 10. Yeni: Dil seçimi (ChatGPT ile çevrildi)

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🔴 | `/language` (veya `/lang`, `/dil`) | "Language / Dil" paneli: Türkçe, English, Bahasa Indonesia, Bahasa Melayu, Filipino, Español, Português, Deutsch, Suomi; seçili dil `> ... <` ile işaretli |
| [ ] | 🔴 | `/proxy` panelinin altındaki "Language / Dil: Türkçe" butonu | Aynı dil panelini açar |
| [ ] | 🔴 | English seç | "Language / Language: English"; bundan sonra Zeus mesajları İngilizce |
| [ ] | 🔴 | İngilizceyken `/proxy`, `/options`, `/host`, `/logs`, `/hotkeys`, `/find` | Panel başlıkları, açıklamalar ve butonlar İngilizce |
| [ ] | 🔴 | İngilizceyken bir özellik aç/kapat (`/reme`, `/ping`) | "Reme Mode: ON" gibi İngilizce durum mesajı |
| [ ] | 🔴 | İngilizceyken `/cd 5`, `/balance`, `/warp` (boş) | Bırakma, bakiye ve kullanım mesajları İngilizce; sayılar ve eşya adları doğru yerde |
| [ ] | 🔴 | Masaüstü konsol | Olay akışı (giriş, dünya, drop/collect) seçilen dilde |
| [ ] | 🔴 | Zeus'u kapatıp aç | Seçilen dil kalır (konsol da açılıştan itibaren o dilde) |
| [ ] | 🔴 | Birkaç dili dene (Bahasa Indonesia, Español, Deutsch) | Metinler okunur; aksanlı harfler düz harf olur (ã→a, ñ→n); Almancada ä/ö/ü → ae/oe/ue |
| [ ] | 🔴 | `/dil tr` | Tekrar Türkçe |
| [ ] | 🟡 | Herhangi bir dilde çevrilmeden Türkçe kalan bir mesaj görürsen | Not al (komutun adı ve mesaj) — listeye ekleyip çevirtirim |

## 11. Paneller ve konsol

| ✓ | Öncelik | Test | Beklenen |
|---|---|---|---|
| [ ] | 🟡 | `/proxy` | Yeni komutlar listede (/language dahil): /host, /pos1 /pos2, /topla, /win1 /win2, /hosttax, /pull /kick /ban, /scan, /hotkeys (her tuş ve fare), /fastdrop, /logs |
| [ ] | 🟡 | `/options` | Fast Drop seçeneği listede; kapatınca kaydediliyor |
| [ ] | 🟢 | `/news` | Banner ve yenilikler |
| [ ] | 🟢 | Masaüstü konsol | Gri olay akışı, sohbet satırları, Enter'da ses yok |

---

**Bilinen sınırlar**
- Drop'u kimin bıraktığını oyun söylemiyor; en yakındaki oyuncuya yazılıyor ve panelde "(tahmini)" olarak işaretleniyor.
- `/topla`, `/win1`, `/win2` ve pathfinding ışınlanma kullanır: ban riski pathfinding ile aynı.
- Fast Drop yığının tamamını bırakır; değerli eşyalarla kullanırken dikkat.
- Çeviriler ChatGPT ile yapıldı ve otomatik kontrolden geçti (sayılar, renk kodları, değişkenler); anlam hatası görürsen bildir.
- Ctrl/Alt'sız tek harf, rakam veya boşluk kısayolları sohbet yazarken de çalışır; Ctrl/Alt kombinasyonları veya fare yan tuşları önerilir.
