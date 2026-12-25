# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

## 2026-12-25: Quellcode unter src/ und kompakter Einstieg

Die 84 C#-Dateien aus dem Root nach src/ verschoben; Projekt-, Ressourcen- und Paketstruktur bleiben unverändert. Die expliziten Compile-Ausschlußsse folgen den Dateien. Das reduziert das Root-Verzeichnis von 94 auf 10 Dateien, ohne Laufzeitlogik zu ändern. Die ausführliche README-Dokumentation bleibt in docs/USER_GUIDE.md erhalten. Verworfen: gleichzeitiges Verschieben der Projektdatei/Ressourcen, weil damit die Paket- und Ressourcenpfade unnötig geändert würden.

## 2026-12-25: Update-Installation nur nach eigener erfolgreicher Release-Abfrage

Problem: Die zuvor erfolgreiche `_latest`-Antwort blieb erhalten, wenn der erzwungene GitHub-Abruf im Installer scheiterte. `InstallAsync` las trotzdem diese alte Version und konnte einen nicht mehr aktuellen Download beginnen. Auch normale Statusaufrufe wiederholten fehlgeschlagene Checks ohne Pause.

Entscheidung: Die Abfrage liefert ihr eigenes unveränderliches Ergebnis (`ReleaseCheck`); Installer und periodische Meldung verwenden ausschließlich dieses Ergebnis. Bei Fehlern bleibt der letzte erfolgreiche Stand nur für die Anzeige erhalten, nicht als Installationsfreigabe. Normale Statusabfragen wiederholen einen Fehler maximal einmal je 30 Sekunden; erzwungene Checks bleiben sofort möglich. Prüfung von Dateigröße, SHA-256, Assembly-Name und Version bleibt unverändert. Kein automatischer Neustart.

Verworfen: Nur `_lastError` nach dem Abruf lesen; ein parallel laufender Check kann diesen gemeinsamen Wert wieder ändern. `_latest` bei Fehlern vollständig löschen würde die letzte bekannte Version auch aus der Anzeige entfernen, ohne den ursprünglichen Check an die Installation zu binden.

Beleg: 29 synthetische Assertions mit Fake-HTTP (503, 404, ungültige Antwort, Entwurf, HTTP-Fehler, Timeout, Cache-Ablauf, Wiederaufnahme); kein Asset-Aufruf bei Fehlern, DLL bleibt unverändert. Lokaler Build und Map-Prüfung; kein Emby-Laufzeittest oder Deployment.

## 2026-12-24: Playlist-Videos nennen ihren Kanal, der Name des Playlist-Besitzers verschwindet (2.1.2.1)

Problem: Ein Video aus einer Playlist trug als Kanal den Besitzer der Playlist. Bei einer eigenen Playlist ist das der Name des Google-Kontos, oft der volle Name. Er stand für jeden Nutzer beim Video, auf der Startseite, in der Suche und in der Studio-Liste.

Ursache: In den Einträgen von `playlistItems` nennt `channelTitle` den Besitzer der Playlist. Der Kanal, der das Video hochgeladen hat, steht in `videoOwnerChannelTitle`. Dieses Feld hat das Plugin nie gelesen.

Entscheidung:
- `ExtractVideos` erkennt an der Form des Eintrags, ob er aus der Suche oder aus einer Playlist kommt, und liest das passende Feld. Fehlt der Name, kommt er aus den Videodetails.
- `MarkChanged` vergleicht jetzt auch den Kanal und setzt bei einem Unterschied `DateModified`. Emby übernimmt den Seriennamen dann in den gespeicherten Eintrag, ohne etwas anderes zurückzusetzen. Damit folgen auch die vorhandenen Videos eines umbenannten Kanals.
- Verglichen werden auch geöffnete Playlists von YouTube Music, und zwar mit jeder gespeicherten Kopie, denn dieselbe Playlist kann in zwei Abschnitten liegen.
- Ein Video, dessen Details gerade fehlen, bleibt unberührt. Es hat keine Laufzeit, und Emby überschreibt die gespeicherte bei jeder Änderung, auch mit nichts.
- Das Studio ändert Emby auf diesem Weg nie: Vor dem Speichern lädt es die gespeicherten Verknüpfungen nach (`EnsureTaggedItemsLoaded`) und überschreibt damit die neuen. Deshalb setzt es `YouTubeSortNameRepairer` nach dem Scan und löscht danach den alten Studio-Eintrag, wenn ihn nichts mehr benutzt. Er fasst nur Videos mit genau einem Studio an. Ein Video ohne Studio liegt in einem persönlichen Ordner, eines mit mehreren hat jemand bearbeitet. Gesperrte Videos und gesperrte Studio-Felder bleiben stehen.
- Emby sucht ein Studio ohne Rücksicht auf Großschreibung und Akzente. Aus „Muller“ wird über das Studio also kein „Müller“, der Eintrag führt wieder zum alten. Der Vergleich im Plugin benutzt dieselbe Regel, und ein Video reiht sich durch seine eigene Reparatur nicht mehr neu ein. Die erste Fassung hatte beides nicht, speicherte so ein Video endlos und kam zu keinem anderen mehr (im Nachbau gefunden, nie veröffentlicht).
- Ein Studio löscht das Plugin über seine ID (`ILibraryManager.DeleteItems`), das entfernt nur den Datenbankeintrag. `DeleteItem` löscht auch den Metadatenordner, und den bildet Emby aus dem Namen. Bei einem Kanal namens „...“ bleibt davon nichts übrig, der Ordner ist dann der aller Studios. In der ersten Fassung waren so die Bilder aller Studios weg (in der Durchsicht gefunden, im Nachbau bestätigt, nie veröffentlicht).

Belege:
- 4.11.0.28, Update von 2.1.2.0: 11 von 211 Videos nannten den Playlist-Besitzer, nach einem Scan und der Wartezeit keines mehr. Alle Marken wie vorher, sein Name steht nicht mehr unter `/Studios`, ein zweiter und dritter Scan schreiben nichts.
- Auf 4.10.3.0, 4.11.0.20 und 4.11.0.28 bestanden: von Hand gesetzter Titel, Tag, Sperre und eigenes Studio; umbenannter Kanal; neuer Name, der sich nur in Akzent und Großschreibung unterscheidet; ein Kanal namens „...“; eine Antwort ohne Besitzerfeld.
- 4.11.0.27, persönliche Ordner: 86 Videos, 8 mit falschem Kanal, nachher keines. Kein Video hat ein Studio, und der Administrator sieht keines. Geöffnete Playlist von YouTube Music: 2 falsch, nachher keines.
- 4.11.0.20, Videos ohne Details: Laufzeiten bleiben, und der Kanal stimmt, sobald die Details wieder da sind.

Verworfen:
- `ForceUpdate` für den Kanal: Das setzt alles zurück, was ein Administrator bearbeitet hat, und das Studio bleibt trotzdem das alte.
- Auf Embys eigenes Aufräumen warten: Es läuft erst nach einem Bibliotheksscan.
- „ - Topic“ am Ende automatisch erzeugter Künstlerkanäle abschneiden: So heißt der Kanal bei YouTube.

## 2026-12-24: Titel in sortierten Kanälen ohne HTML-Zeichen (2.1.2.1)

Problem: In Kanälen, die nach Aufrufen, Bewertung oder Relevanz sortiert sind, standen Titel wie `Tom &amp; Jerry&#39;s`.

Ursache: Diese Sortierungen gehen über `search.list`, und dort sind Texte HTML-kodiert. Seit dem 21.11. dekodierte `ExtractVideos` nur noch, was der Aufrufer als Suche angab, und für einen Kanal gab er immer „Playlist“ an.

Entscheidung: Der Parameter entfällt. Bei einem Suchtreffer ist `id` ein Objekt, bei einem Playlist-Eintrag eine Zeichenkette. Danach richten sich Text und Kanal. Gespeicherte Titel zieht `MarkChanged` nach, wie jeden geänderten Titel.

Belege: 4.10.3.0, 4.11.0.20 und 4.11.0.28: Ein Titel mit `&`, `'`, `"` und `<` steht in einem nach Aufrufen sortierten Kanal nach dem nächsten Scan richtig da, auch bei gespeicherten Videos.

Verworfen: Immer dekodieren. Titel aus Playlists sind nicht kodiert, ein Video über `&amp;` hieße dann falsch.

## 2026-12-24: Sortiernamen, Bilder, Studios: eine Warteschlange, die auf die Datenbank wartet (2.1.2.1)

Problem: Hielt ein anderer Vorgang Embys Datenbank gerade gesperrt, ging der Sortiername eines neuen Videos bis zum nächsten Neustart verloren. Das Video stand so lange an der falschen Stelle.

Ursache: Der zweite Versuch hing am Wort „locked“ in `Exception.Message`. Embys SQLite-Ausnahme schreibt dort immer nur „Exception of type … was thrown.“, den Grund nennt sie allein in `ToString()`. Der zweite Versuch lief also nie. Daneben fielen drei weitere Punkte auf: Die Warteschlange hob das Objekt aus dem Ereignis auf und schrieb es Minuten später zurück, mit allem, was inzwischen veraltet war. Verlorene Bilder reparierte ein eigener Weg an der Warteschlange vorbei, ebenfalls mit einer alten Kopie. Und beim Start lud das Plugin die ganze Bibliothek, um darin seine Videos zu finden.

Entscheidung:
- Die Warteschlange merkt sich nur IDs und liest jedes Video erst, wenn es an der Reihe ist. Gelöschte fallen weg. Sortiername, Bild und Studio gehen in einem Speichervorgang hinaus.
- Meldet die Datenbank „is locked“, wartet der Schritt und beginnt alle zwei Sekunden neu, bis er durchgeht. Das Log nennt den Grund einmal je Sperre.
- Beim Start fragt das Plugin nur die Einträge seines eigenen Kanals ab.

Belege: Ein fremder Prozess sperrte die Datenbank dreimal für je 15 Sekunden: alle 11 Videos gespeichert, auf 4.10.3.0, 4.11.0.20 und 4.11.0.28. Ein gelöschtes Vorschaubild ist nach weniger als einer Sekunde wieder da. Videos, die während der Wartezeit verschwinden, führen zu keinem Fehler mehr (4.11.0.27).

Verworfen: Nach fünf Versuchen aufgeben. Mit drei Sperren von je 15 Sekunden blieben im Nachbau zwei von elf Videos übrig.

## 2026-12-24: Pluszeichen in Embys Klassennamen: Harmony findet die Klasse wieder (2.1.2.1)

Problem: Auf der Beta 4.11.0.24 ließ sich keine Methode des `LibraryManager` patchen, und der Eintrag vom 09.12. gab `,`, `+` und `\` im Klassennamen die Schuld. Emby würfelt die Namen seiner internen Klassen für jede Version neu aus. Welche Klasse es trifft, ist Zufall, und es kann auch eine treffen, für die das Plugin keinen Ersatzweg hat.

Ursache: Es ist allein das Pluszeichen. MonoMod (in Harmony) vergleicht beim Kopieren einer Methode die Klasse mit `FullName.Replace("+", "/")`. Das ist für verschachtelte Klassen gedacht, deren Namen .NET mit einem Plus schreibt. Eine Klasse mit einem Plus im eigenen Namen findet es so nie, und jede Methode, die ein Mitglied dieser Klasse benutzt, scheitert.

Entscheidung:
- Vor dem ersten Patch ergänzt `ObfuscatedNames` in MonoMod den fehlenden genauen Vergleich, nur für nicht verschachtelte Klassen mit einem Plus im Namen. Was vorher passte, passt weiter. Dieselbe Klasse steckt in Elias' anderen Plugins mit Harmony, die gemeinsame ID verhindert, dass sie doppelt greift.
- Der Ersatzweg `WherePrefix` bleibt für Versionen, in denen sich der `LibraryManager` aus einem anderen Grund nicht patchen lässt.
- `HarmonyNativeHelper` nimmt `CreateHelper` auch mit dem dritten Parameter aus Harmony 2.4.3. Hat ein anderes Plugin diese Fassung zuerst geladen, arbeitet unseres mit ihr.

Belege:
- Jede Methode der betroffenen Klassen wirklich gepatcht, ohne laufenden Server. 4.11.0.20: vorher scheiterten 184 von 1.114, 4.11.0.24: 647 von 1.230, 4.11.0.27: 257 von 1.091, 4.11.0.28: 347 von 1.184. Nachher keine, auf .27 und .28 je eine einzige, die Harmony aus einem anderen Grund nicht kopieren kann und die das Plugin nicht braucht. 4.10.3.0 verschleiert nichts, dort klappten vorher und nachher alle 907.
- Laufendes 4.11.0.24: „Personal catalog visibility ready (4 bindings)“ statt des Ersatzwegs.
- Laufendes 4.11.0.28 mit eingebettetem Harmony 2.4.3: dieselben Hooks wie mit 2.4.2, auch wenn `/tmp` keinen ausführbaren Code erlaubt.

Verworfen: Auf Harmony 2.4.3 wechseln (Oktober 2026, die neueste stabile Fassung). Der Vergleich steht dort genauso. Für die übrigen Änderungen (Suche nach `libclrjit`, Speicher unter Windows, Aufräumen der Hilfsdatei) ist hier kein Fehler bekannt.

## 2026-12-24: Emby 4.11.0.28: Ein Ersatzweg fällt weg, kein Umbau (2.1.2.0)

Anlass: Die Beta 4.11.0.28 erschien am 23.12., nach der Prüfung von 2.1.2.0. Im Nachbau verhält sich das Plugin dort wie auf 4.11.0.27. Eine Prüfung der Hook-Ziele ohne laufenden Server zeigte einen Unterschied: Der Erbauer der WHERE-Klausel gilt für `EmbyPatchSafety` jetzt als geschützt. Er ruft einen Helfer von 115 Byte auf, und dieser entschlüsselt Texte über zwei Funktionen auf Modulebene. Der JIT kann einen so kurzen Helfer in die gepatchte Kopie einbetten, dann hängt der Aufruf.

Folge: Der Ersatzweg für persönliche Ordner mit dem Schnappschuss (`WherePrefix`) steht auf 4.11.0.28 nicht bereit. Er wird dort auch nicht gebraucht, weil sich die Abfrage im `LibraryManager` patchen lässt („Personal catalog visibility ready (4 bindings)“). Auf 4.11.0.24 war es umgekehrt. Welche Methoden Emby schützt, wechselt also von Build zu Build.

Entscheidung: Nichts umbauen und nach jeder neuen Beta beide Ziele prüfen. Fallen einmal beide aus, bleiben vorhandene persönliche Ordner stehen und verborgen („Fehlt der Sichtbarkeits-Schutz teilweise, bleiben Ordner stehen“, 2.1.1.9).

Belege:
- 4.11.0.28 gegen 4.11.0.27: Wiedergabe mit Leiter, Untertiteln und Web-Client, zwölf Störfälle beim Kanalabgleich, persönliche Ordner in zwölf Fällen, Livestreams, Trailer, Startseitenzeilen, neue Uploads ohne Abgleich und die Einstellungsseite. Gleiche Ergebnisse, bis auf Zeiten.
- Alle 526 Typen und 3.610 Member, auf die die DLL verweist, gibt es dort noch.
- Emby-Update mit 2.1.2.0 von 4.11.0.20 und 4.10.3.0 auf 4.11.0.28: kein Video und keine Marke verloren.
- 2.1.0.9 verliert auf 4.11.0.28 die Kanalordner wie auf 4.11.0.27. Der Update-Knopf dieser Version installiert 2.1.2.0 dort trotzdem.

Verworfen: Den Helfer vom Einbetten ausnehmen, damit der Ersatzweg wieder geht. Auf 4.11.0.28 bringt das nichts, und ein Fehler an dieser Stelle hält den ganzen Server an.

## 2026-12-23: Abos aus Dritt-Apps können fehlen: Hinweis in Hilfe und Anleitung (2.1.2.0)

Anlass: Am 16.12. zeigte youtube.com für ein Google-Konto 13 Abos, die Data API lieferte 7. Das Plugin hatte keins weggelassen. Die fehlenden sechs waren in der YouTube-App eines Drittanbieters abonniert worden. Nach dem erneuten Abonnieren auf youtube.com oder in der offiziellen App kamen alle 13 über die API. Warum YouTube solche Abos nur auf der Website führt, lässt sich von außen nicht belegen.

Entscheidung: Die Seite „My YouTube“, Schritt 6 der Google-Anleitung in den Einstellungen und `docs/GOOGLE_SIGNIN.md` nennen den Fall und die Lösung. Das README folgt mit dem Release.

Verworfen:
- Fehlende Kanäle zusätzlich per @handle eintragen: Der Ordner „Subscriptions“ soll genau die Abos des Kontos zeigen (Elias, 16.12.).
- Die Data Portability API: höchstens ein Export in 24 Stunden, ein eigener Scope der Stufe „Sensitive“, Zugriff für längstens 180 Tage und laut [Anleitung](https://developers.google.com/data-portability/user-guide/time-based) eine Anmeldung mit Rückruf-Adresse, die ein Heimserver nicht hat. Ob ihr Export die Liste der Website enthält, ist nicht geprüft.

## 2026-12-23: Untertitel mit Grafikkarte: Den Text zeichnet immer die CPU (2.1.2.0)

Problem: Rechnet Emby 4.11 ein Video auf der Grafikkarte um und sind Untertitel eingeschaltet, fehlen nach jedem Sprung die ersten Zeilen (im Nachbau 9 bis 18), und die Qualität wechselt während der Wiedergabe nicht mehr. Mit Embys Standard für AMD endet das Video außerdem zu früh. Kann der Treiber keine Bilder überlagern (Radeon 680M, auf Elias' Server am 29.11. auch mit Embys eigenem ffmpeg nachgestellt), bricht ffmpeg sofort ab, und der Start hängt. Auf Elias' Server schreibt ein Wrapper den Befehl um, dort startet das Video. Die übrigen Fehler zeigt auch eine Kopie dieses Wrappers, und die Qualitätsleiter des Servers läuft mit Untertiteln nicht.

Ursache: Das Plugin lässt eigene Untertitel von libass auf der CPU einbrennen und vermerkt das in Embys Verarbeitungsplan (`WillDoInHardware`). Emby 4.10 fragt diesen Plan. Die Hardware-Pipelines von 4.11 fragen ihn nicht. Dort entscheidet die Einstellung der Grafikkarte für Text-Untertitel (`GpuConfig.TextSubtitlePattern`), ab Werk `HardwareOverlay` für AMD und `HardwareGraphicSubs` für NVIDIA und Intel. Der Text läuft dann als eigener Eingang durch `textsub2video` oder `text2graphicsub`. Beide lassen nach einem Sprung den Anfang aus, und Embys Overlay für AMD trägt `shortest=1`, endet also mit den Untertiteln.

Entscheidung:
- Ein Prefix auf `PipelineBuilderBase.SetupVideoPipeline` gibt der Pipeline eine Kopie ihrer Konfiguration mit `SoftwareClassic`, wenn der Befehl eine Untertiteldatei des Plugins einbrennt. Die Pipeline gehört zu genau einem Befehl, die Konfiguration teilen sich alle. Filme, andere Untertitel und die Einstellung des Nutzers bleiben, wie sie sind.
- Entpackt und kodiert wird weiter auf der Grafikkarte. Dazwischen liegt das Bild im Hauptspeicher, und libass schreibt den Text hinein.
- `YouTubeAdaptiveOutput` erkennt diese Form (`-hwaccel` ohne `-hwaccel_output_format`) und behandelt sie wie Entpacken auf der CPU: feste Größe am Anfang der Kette, `-reinit_filter 0`, höchstens 1080p. So wechselt die Qualität auch mit Untertiteln, auf AMD und bei H.264 auf NVIDIA. Intel über Quick Sync und VP9 auf NVIDIA bleiben auf der Startstufe, mit und ohne Untertitel (nächster Eintrag).
- Fehlt die Einstellung (Emby 4.10) oder ist sie nicht eindeutig zu finden, setzt das Plugin diesen einen Hook nicht. Die Logzeile „Native subtitle rendering installed“ nennt auf 4.11 fünf Hooks, vorher waren es vier.

Belege:
- Emby 4.11.0.27 und 4.11.0.20 bekamen eine nachgeahmte Kartenerkennung für AMD und NVIDIA, 4.11.0.27 auch für Intel. Ein Testhook schrieb für dieselbe Wiedergabe den Befehl auf, den Emby für jede Karte baut, mit H.264 und VP9, vor und nach dem Fix (288 Befehle auf 4.11.0.27). Ohne Untertitel ändert der Fix keinen Befehl.
- Dieselben Ketten liefen in Software mit dem ffmpeg beider Versionen, zehn Minuten Video, alle vier Sekunden eine Zeile. Vorher fehlten nach einem Sprung auf 1:00 oder 5:00 mit der AMD-Kette 12 bis 18 Zeilen, mit der von NVIDIA und Intel 9 oder 10, mit dem Overlay von NVIDIA 11 am Anfang und weitere im Verlauf. Standen Untertitel nur in den ersten 100 s, endete die AMD-Ausgabe nach 35 s. Reichten sie bis zum Ende, kamen 546 von 600 s. Nachher sind alle Zeilen da, das Video ist vollständig, und Bild und Ton liegen so nah beieinander wie vorher.
- Die Kopie von Elias' Wrapper und Leiter liefert mit dem neuen Befehl drei Stufen, mit dem alten nur eine.
- Der Text kostet wenig: 3840x2160 mit 60 Bildern je Sekunde läuft auf vier Kernen mit 2,1 GHz mit 732 Bildern je Sekunde durch diesen Teil.
- Auf Elias' Radeon 680M (Nacht zum 24.12., ffmpeg aus Emby 4.11.0.20, eigener Container neben dem Live-Server) lief der neue Befehl mit einem Testvideo, das ständig zwischen 1080p, 720p und 360p wechselt: H.264 und VP9, ab 0:00 und nach einem Sprung auf 1:00, mit dem Wrapper des Servers und ohne. Alle Zeilen sind da, die Ausgabe behält ihre Größe, Bild und Ton liegen höchstens 58 ms auseinander. Ein Video läuft mit 2,9- bis 3,4-facher Echtzeit, ohne Untertitel mit 3,5-facher. Vier zugleich schaffen je 1,7- bis 1,8-fache Echtzeit, die Leiter des Servers setzt dabei zwei davon nach ihrer Sparregel auf 720p. Der alte Befehl bricht beim ersten Größenwechsel ab, ohne Wrapper schon beim Start.

Offen: Für Intel und NVIDIA gibt es keine Hardware zum Testen.

Verworfen:
- Die Einstellung der Grafikkarte dauerhaft umstellen: Sie gehört dem Nutzer und gilt auch für seine Filme.
- Die Hardware-Pipelines wie auf 4.10 über ihre überschriebene Methode packen: Sie lassen sich trotz verschleierter Namen an der Form erkennen und patchen (13 Hooks). Der Befehl blieb gleich, weil sie `WillDoInHardware` nicht lesen.
- Nur `shortest=1` streichen: Dann stimmt das Ende. Die Zeilen nach dem Sprung fehlen weiter, und auf der Radeon fehlt das Overlay.
- Nur AMD umstellen: Auch bei NVIDIA und Intel fehlt nach jedem Sprung der Anfang.
- Mit Untertiteln über 1080p gehen: Nach einem Wechsel auf eine kleinere Stufe müsste die CPU jedes Bild auf 4K vergrößern, und jedes Bild geht in den Hauptspeicher und zurück. Eine Radeon 680M schafft 4K schon ohne Untertitel nur knapp in Echtzeit (15.12.: 1,2x).

## 2026-12-23: Intel Quick Sync und NVIDIAs cuvid-Decoder: Die Qualität bleibt auf der Startstufe (2.1.2.0)

Problem: Seit 2.1.1.0 wechselt das Plugin die Qualität auch auf Intel (QSV) und NVIDIA während der Wiedergabe. Beides entstand ohne echte Hardware. Nach ffmpegs Quelltext bricht auf Intel der erste Wechsel das Video ab (außer auf neuerer Hardware mit Emby 4.11), und bei VP9 auf NVIDIA kommt nach dem ersten Wechsel auf eine größere Stufe kein Bild mehr. In einem öffentlichen Release steckt das nicht, V2.1.0.9 hat noch keine Leiter.

Ursache:
- Ändert sich die Bildgröße, baut ffmpeg die Filterkette neu. Die Bilder kommen danach aus einem neuen Vorrat auf der Grafikkarte. Hat der Vorrat eine feste Größe, nimmt Intels Encoder nur Bilder aus dem, mit dem er geöffnet wurde (`ff_qsv_find_surface_idx`, sonst `AVERROR_BUG`). Im ffmpeg 5.1 von Emby 4.10 ist die Größe immer fest. Im ffmpeg 8.0 von Emby 4.11 ist sie nur mit einer Intel-Laufzeit ab 2.9 offen, und mit Untertiteln (`hwupload=extra_hw_frames=16`) auch dort fest.
- VP9 entpackt Emby auf NVIDIA mit `vp9_cuvid`. Dieser Decoder behält den Vorrat der ersten Größe und lehnt jedes größere Bild ab (`cuvid_handle_video_sequence`: „AVHWFramesContext is already initialized with incompatible parameters“). H.264 entpackt Emby mit ffmpegs eigenem Decoder und `-hwaccel cuda`, der legt bei jeder Größe einen neuen Vorrat an.

Entscheidung:
- `YouTubeAdaptiveOutput.HardwareDecoded` passt nur noch Befehle mit `-hwaccel vaapi` und mit `-hwaccel cuda` ohne cuvid-Decoder an. Alle anderen bleiben, wie Emby sie baut, und die Qualität bleibt auf der Stufe der Startmessung. Das Log nennt den Grund, zum Beispiel „Adaptive output not fixable (qsv decoding, h264_qsv)“.
- Entpackt die CPU und kodiert Intel, wechselt die Qualität weiter. Die Kette beginnt dort mit dem Software-`scale`, und `-reinit_filter 0` verhindert den Neubau.
- Kodiert Intel über VAAPI (`h264_vaapi`), passt das Plugin den Befehl an, wenn auch VAAPI entpackt, wie auf AMD. Emby 4.11 entpackt dort ab Werk mit Quick Sync. Diese Befehle blieben schon vorher auf der Startstufe.

Belege: der Quelltext von ffmpeg n5.1 und n8.0 (`qsv.c`, `qsvenc.c`, `qsvvpp.c`, `vf_scale_qsv.c`, `cuviddec.c`, `nvenc.c`). Auf Emby 4.11.0.27 mit nachgeahmten Karten ändern sich nur die Befehle mit QSV und mit `vp9_cuvid`, sie sind jetzt wieder die von Emby (plus `-frame_drop_threshold`). Eigene Hardware von Intel oder NVIDIA gibt es zum Testen nicht.

Verworfen:
- Als „untested“ eingeschaltet lassen: Eine feste Qualität stört weniger als ein Video, das nach jedem Neustart wieder abbricht.
- Auf Intel nach dem Alter der Laufzeit entscheiden: Auf neuer Hardware kann der Wechsel gehen ([Bericht zu einer Flex 140](https://ffmpeg.org/pipermail/ffmpeg-user/2024-September/058655.html)), aber der Befehl nennt die Version nicht, und mit Untertiteln reicht auch eine neue nicht.
- Auf Intel jedes Bild vor dem Encoder in den Hauptspeicher holen, auf NVIDIA `vp9_cuvid` durch `vp9` ersetzen: Beides kann gehen. Ohne Test auf einer echten Karte wäre damit auch die Wiedergabe in Gefahr, die heute funktioniert.

## 2026-12-23: Die Größengrenze des Plugins überschreibt Embys Größe nicht mehr (2.1.2.0)

Problem: Ein Client mit Bitratengrenze bekam YouTube auf Emby 4.10.3.0 und 4.11.0.20 in voller Größe, zum Beispiel 1080p mit 1,3 Mbit/s. Einen Film mit derselben Grenze liefert Emby in 720x404. Auf 4.11.0.27 passte auch YouTube. Der Fehler steckt seit V2.0.13.0 im Plugin, auch im Release V2.1.0.9.

Ursache: Der Postfix auf `ApplyCodecResolutionLimits` trug immer eine Grenze ein, bei einer 1080p-Quelle also `MaxHeight=1080`. Emby rechnet die Größe für dieselbe Anfrage mehrmals aus. Beim nächsten Mal sieht `ResolutionNormalizer` eine Höhe, die nicht kleiner ist als die der Quelle. 4.10.3.0 und 4.11.0.20 verwerfen dann beide Grenzen, auch die Breite, die Emby gerade für die Bitrate gewählt hat. 4.11.0.27 verwirft nur die überflüssige.

Entscheidung: `ApplyOutputLimit` rechnet aus, wie groß das Bild mit Embys eigenen Grenzen wird. Passt es unter die Grenze des Plugins, bleibt alles, wie Emby es gesetzt hat. Nur ein größeres Bild wird begrenzt, wie bisher.

Belege: Dasselbe Video und ein Testfilm auf 4.11.0.20: mit 3 und 1,5 Mbit/s vorher 1080p, nachher 720p und 404p wie der Film. Auf 4.10.3.0 kommen mit 1,5 Mbit/s jetzt ebenfalls 404p. Von 135 Befehlen (CPU, AMD, NVIDIA) ändern sich dort nur die mit Bitratengrenze, auf 4.11.0.27 ändert sich von 225 keiner. Ein Nachbau von Embys Rechnung mit 4752 Kombinationen aus Quelle, Bitrate, Client- und Plugin-Grenze ergibt überall Embys Größe, solange sie unter der Grenze des Plugins liegt.

Verworfen:
- Nur `MaxWidth` setzen: Hochkant-Videos und 4:3 brauchen die Grenze der Höhe.
- Die Grenze nur beim ersten Lauf setzen: Das Plugin müsste sich jede Anfrage merken.

## 2026-12-23: Zwei Geräte, ein Video: Die Bitratengrenze des einen bremst das andere nicht mehr (2.1.2.0)

Problem: Schauten zwei Geräte dasselbe Video und hatte eines eine Bitratengrenze (im Test 1,5 Mbit/s, also 404p), litt das andere. Startete es nach dem begrenzten, begann es in 480p und erreichte 1080p erst nach drei Segmenten. Dasselbe geschah, wenn ein Gerät selbst von 1,5 Mbit/s auf volle Qualität stellte. Starteten beide im selben Moment (denkbar bei einer Emby-Party), blieb das volle Gerät bis zum nächsten Sprung in 480p. Die Leiter gibt es seit 2.1.1.0, im Release V2.1.0.9 steckt der Fehler nicht.

Ursache: Alle Zuschauer eines Videos teilen sich dessen Leiter. Zu jedem ffmpeg-Befehl setzt das Plugin die Obergrenze, also die günstigste Stufe, die die Ausgabe füllt. Der nächste ffmpeg-Lauf, der die Playlist liest, übernimmt sie. Dabei senkte die Obergrenze auch die gemerkte Stufe des Videos, mit der jeder neue Lauf beginnt. Und von zwei Befehlen im selben Moment galt für beide Läufe der letzte.

Entscheidung:
- Die gemerkte Stufe bleibt. Die Obergrenze gilt für den Lauf, der sie übernimmt (`Reader.Ceiling`).
- Kommen innerhalb von drei Sekunden Befehle mehrerer Zuschauer für dasselbe Video, gelten für alle dieselben Werte: Gewechselt wird nur, wenn alle Befehle es vertragen, und es gilt die höchste Obergrenze, bei verschiedenen Grenzen höchstens 1080p. Damit ist egal, welcher ffmpeg zuerst liest. Das begrenzte Gerät holt in diesem Fall größere Bilder, als es ausgibt. Mehr als 1080p entpackt eine CPU nicht in Echtzeit, und welcher Lauf die CPU nimmt, ist offen.
- Der nächste Befehl desselben Zuschauers ersetzt seinen letzten. Springt er oder baut Emby nach einem gescheiterten Start sofort einen Befehl ohne Grafikkarte, zählt nur der neue. Den Zuschauer erkennt das Plugin am Ausgabepfad, den Emby aus der Play-Session bildet.
- Die Listen der Stufen werden verglichen, solange irgendein Zuschauer des Videos sie erreichen darf. Bisher zählte nur die Obergrenze des letzten Befehls.

Belege: Auf 4.11.0.27 blieb das volle Gerät vorher bei 6 von 6 gemeinsamen Starts in 480p. Nachher kamen auf 4.11.0.27, 4.11.0.20 und 4.10.3.0 bei allen gemeinsamen Starts 1080p an, und die Ausgabe des begrenzten Geräts blieb 720x404. Die 17 Kombinationen aus einem bis drei Zuschauern, Reihenfolge und Abstand prüft ein Test direkt an der gebauten DLL. Eine echte Emby-Party habe ich nicht getestet.

Offen: Die gemerkte Stufe gilt weiter für das Video. Fällt ein Zuschauer wegen einer langsamen Leitung auf 360p, beginnt auch der nächste Sprung eines anderen dort. Beide holen ihre Segmente über dieselbe Leitung.

Verworfen:
- Die Obergrenze in die Adresse schreiben, die ffmpeg liest: Der Befehl nennt nur das Manifest auf der Platte. Das Plugin bräuchte je Obergrenze ein eigenes.
- Die Läufe der Reihe nach den Befehlen zuordnen: Zwei gleichzeitig gestartete Prozesse lesen nicht sicher in dieser Reihenfolge, und ein Lauf, der vor dem Lesen endet, verschiebt alle folgenden.

## 2026-12-23: Katalog: Eine fehlende Antwort ist keine leere Liste (2.1.1.9)

Problem: Fiel die YouTube-API während eines Kanal-Scans aus, war das Kontingent aufgebraucht oder der API-Schlüssel ungültig, verschwanden Videos, Ordner, Gesehen-Marken und Fortsetzen-Stellen aus Emby. Nach dem Ausfall kamen die Videos als neue Einträge ohne Marken zurück. Im Nachbau verlor 2.1.1.7 so alle 213 Videos.

Ursache: Emby nimmt jede Liste, die ein Kanal-Plugin liefert, als vollständig. Was darin fehlt, löscht es samt Wiedergabestand. Der Katalog machte aus einer gescheiterten Anfrage „No results found.“, eine Meldung oder eine halbe Liste. Nur eine Ausnahme lässt Emby den gespeicherten Inhalt behalten. An der Wurzel beendet sie den Scan dieses Kanals, in einem Unterordner bleibt nur dieser Ordner stehen.

Entscheidung:
- `YouTubeFolderRead` begleitet jeden Aufruf von `GetChannelItems`. Jede Stelle, der eine Antwort fehlt, meldet das mit einem lesbaren Grund (`Fail`), egal wie tief sie sitzt. Hat der Ordner in Emby schon Inhalt, wird daraus am Ende eine Ausnahme und eine Logzeile. Ein leerer Ordner zeigt, was da ist, oder den Grund.
- Die Wurzel nennt bei einer Störung die gespeicherten Ordner weiter. So hält ein Handle, das YouTube nicht kennt oder gerade nicht auflöst, die übrigen Kanäle nicht auf.
- Eine leere erste Seite gilt nur, wenn YouTubes eigener Zähler (`statistics.videoCount`, `itemCount`, eine Einheit) ebenfalls 0 sagt. Bei Suchen gibt es keinen Zähler, dort bleibt der alte Inhalt stehen.
- Eine Liste mit Lücken ist auch keine vollständige: eine spätere Seite ohne Einträge, oder eine volle Seite ohne Verweis auf die nächste, obwohl YouTube mehr zählt.
- Nennt die Liste ein Video und fehlen nur dessen Details, bleibt der gespeicherte Eintrag mit seinem Titel. Heißt es in der Liste „Private video“ oder „Deleted video“, geht er.
- Eine ältere Antwort aus dem Zwischenspeicher füllt während eines Ausfalls nur Ordner, die noch leer sind. Ein Ordner mit Inhalt kann schon neuere Videos haben als diese Antwort.
- Kennt YouTube eine eingetragene Playlist nicht mehr (privat oder gelöscht), bleibt ihr Ordner, bis der Eintrag in den Einstellungen entfernt wird. Ein Kanal, der alle Videos offline genommen hat (Liste 404, Zähler 0), leert sich.
- Für leere Abos, Playlists und Likes eines Google-Kontos, für Listen ohne Zähler und für Lücken gibt es keine zweite Quelle. So eine Antwort gilt erst, wenn jede Abfrage seit zwölf Stunden dasselbe sagt (`YouTubeFolderRead.Doubt`). Eine Störung ist bis dahin vorbei, und wer sein letztes Abo kündigt, sieht das spätestens am nächsten Tag. Die Frist steht nur im Speicher und beginnt nach einem Neustart neu.
- Ohne API-Schlüssel bleibt alles stehen, dazu kommt der Hinweis als eigener Eintrag.
- Persönliche Ordner bleiben auch, wenn die Google-Anmeldung abgelaufen ist, der Nutzer gesperrt ist oder die Profildatei nicht lesbar ist. Wer sich abmeldet, ein Abo entfernt oder dessen Konto gelöscht wird, verliert genau diese Ordner.
- `YouTubeAdminProvenance` merkt sich die Zuordnung von Handle zu Kanal-ID, solange das Handle in der Liste steht. Früher verwarf jede Änderung der Liste alle Zuordnungen.

Belege: Emby 4.11.0.27, 4.11.0.20 und 4.10.3.0, Zwischenspeicher vorher gelöscht, zwölf Störungen (HTTP 500, Kontingent, ungültiger Schlüssel, Verbindungsabbruch, Anmeldeseite eines WLANs, fehlende Listen, fehlende zweite Seite, fehlende Details, fehlende Kanalantwort, gesperrte Kanalseiten, HTTP 200 mit leerer Liste, alles zusammen): 213 Videos, 27 Ordner und alle Marken unverändert. Auf 4.11.0.27 dazu Schlüssel entfernt, falscher Schlüssel, Tippfehler im Handle, umbenanntes Handle, derselbe Kanal als Handle und als ID. Persönliche und Google-Ordner mit 297 Videos auf allen drei Versionen ebenso unverändert, die alte Version verlor bei HTTP 500 alle 297.

Lücken, fehlende Details, private Playlists und die Zwölf-Stunden-Regel kamen in der Schlussprüfung dazu. Nachgeprüft mit dem fertigen Build gegen eine kleine Nachbildung von Emby und YouTube, 26 Störfälle, davor und danach: private Playlist, die wieder öffentlich wird, 30 zu 50 von 50 Marken; leere zweite Seite 70 zu 140 von 140; zwei fehlende Details 48 zu 50 von 50. Entfernte Videos, eine geleerte Playlist und ein Kanal ohne Videos kommen weiter in Emby an.

Verworfen:
- Bei einem Ausfall die gespeicherten Einträge aus der Bibliothek noch einmal als Liste liefern: Das Plugin müsste jedes Feld nachbauen, und jede Lücke darin schreibt Emby in die Datenbank.
- Nur ältere Antworten von der Platte nehmen: Nach dem Leeren des Zwischenspeichers, bei persönlichen Ordnern (dort liegt nie etwas auf der Platte) und nach 30 Tagen fehlen sie. Als erste Hilfe bleiben sie.
- Ordner mit einer Meldung füllen: Genau dieser eine Eintrag war die „vollständige“ Liste, die alles andere gelöscht hat.
- Eine unklare Antwort für immer ablehnen: Ein Ordner, dessen Zähler nie zur Liste passt, bekäme nie wieder ein neues Video.
- Eine unklare Antwort beim zweiten Mal glauben: Zwischen zwei Abfragen liegen oft nur Minuten.

Bewusst so: Eine Playlist, die in YouTube wirklich geleert wurde (Zähler 0), leert sich auch in Emby. Findet eine Suche nichts mehr, bleiben ihre alten Treffer stehen, bis sie wieder etwas findet.

## 2026-12-23: Ein Kanal behält seinen ersten Aufbau (2.1.1.9)

Problem: Ein Kanal ohne Shorts und Live-Streams zeigt seine Videos direkt, sonst in den Unterordnern Videos, Shorts und Live. Der erste Short oder Livestream wechselte die Form, sein Ende wechselte sie zurück. Jeder Wechsel legte alle Videos des Kanals neu an, ohne Marken. Im Versuch kostete ein einziger neuer Livestream 54 Einträge ihre Marken.

Ursache: Emby kann einen Eintrag nicht in einen anderen Ordner verschieben. Es löscht ihn und legt ihn neu an.

Entscheidung:
- Die Form, die ein Kanal zuerst bekommen hat, bleibt. Zeigt er seine Videos direkt, kommen Shorts- und Live-Ordner daneben. Hat er einen Videos-Ordner, bleibt der auch ohne Geschwister.
- Der Shorts-Ordner bleibt, solange etwas darin liegt, denn die Shorts-Seite eines Kanals nennt nicht jeden Short.
- Antworten auf die Frage „Short oder nicht“ liegen auf der Platte: einen Tag, nach einer Bestätigung 90 Tage. Fehlt die Antwort, gilt die bisherige Einordnung aus Emby. Ein langes Video mit „#shorts“ im Text ist kein Short.

Belege: 4.11.0.27, alte gegen neue Version, neu angelegte Einträge ohne Marke: Livestream beginnt 9 zu 1, endet 9 zu 1, erster Short 10 zu 1, Shorts-Seite ohne Einträge 58 zu 0, wieder live 54 zu 1, Shorts-Prüfung gesperrt 3 zu 0. Der eine Eintrag ist jeweils der neue selbst.

Verworfen: Immer Unterordner anlegen. Das hätte beim Update jeden flachen Kanal einmal neu angelegt, also genau den Schaden erzeugt.

## 2026-12-23: Eine abgebrochene Kanalaufgabe löscht den YouTube-Kanal nicht mehr (2.1.1.9)

Problem: Wer die Emby-Aufgabe „Refresh Internet Channels“ abbrach, verlor den ganzen YouTube-Kanal mit allen Ordnern und Marken. Dasselbe passiert laut Emby-Quelle, wenn der Server währenddessen beendet wird oder die Datenbank in dem Moment gesperrt ist.

Ursache: `RefreshChannelsScheduledTask` löscht am Ende jeden Kanal, den sie nicht fertig bearbeitet hat. Sie unterscheidet nicht zwischen „Plugin entfernt“ und „Aufgabe abgebrochen“.

Entscheidung: `YouTubeChannelDeleteGuard` hängt an `IItemRepository.DeleteItems(long[])` und wirft eine `OperationCanceledException`, wenn der eigene Kanal in der Liste steht. Solange das Plugin installiert ist, gibt es keinen Grund, ihn zu löschen. Ohne Plugin läuft der Hook nicht, dann räumt Emby wie bisher auf. Der Hook bleibt auch beim Herunterfahren aktiv, weil das einer der Fälle ist.

Belege: Aufgabe auf 4.11.0.27, 4.11.0.20 und 4.10.3.0 mitten im Lauf abgebrochen: Kanal, alle Einträge und Marken bleiben, das Log nennt den verhinderten Löschversuch. Die alte Version verlor den Kanal. Server mitten im Scan beendet: nichts verloren.

Verworfen:
- Das Löschen still überspringen: Emby macht danach weiter, entfernt die Bilder und meldet die Einträge als gelöscht.
- An `LibraryManager` ansetzen: Dessen Methoden lassen sich ab 4.11.0.24 nicht mehr hooken, die des Repositorys schon.

Derselbe Fehler in Emby trifft auch Kanäle anderer Plugins. Die schützt der Hook nicht.

## 2026-12-23: Titel, Ordnernamen und Laufzeiten ziehen nach (2.1.1.9)

Problem: Ein umbenanntes Video oder ein umbenannter Kanal behielt in Emby für immer den alten Namen. Ein Video, das beim ersten Einlesen noch keine Laufzeit hatte, bekam nie eine.

Ursache: Emby ändert einen gespeicherten Kanal-Eintrag nur, wenn die Liste das verlangt. `DateModified` neuer als der gespeicherte Stand setzt die Laufzeit und den Namen eines Ordners. Den Titel eines Videos ändert nur `ForceUpdate`, das dabei viele weitere Felder zurücksetzt.

Entscheidung: `YouTubeFolderRead.MarkChanged` vergleicht die fertige Liste mit dem Bestand und setzt nur bei einem echten Unterschied `DateModified` oder `ForceUpdate`. `ForceUpdate` bekommt nur ein Video, an dem niemand etwas bearbeitet hat (kein gesperrtes Feld, keine Tags, keine Altersfreigabe). Embys Editor sperrt jedes Feld, das dort geändert wird, selbst. Eigene Namen bleiben deshalb stehen.

Für Abfragen wichtig: Emby lädt nur die Spalten, die in `DtoOptions` stehen. Die Laufzeit (`RunTimeTicks`) gehört nicht zum Standard, und eine nicht geladene Spalte sieht aus wie eine leere. Beim ersten Versuch wurde deshalb jedes Video bei jedem Scan neu gespeichert.

Belege: 4.11.0.27, 4.11.0.20, 4.10.3.0: Namen und Laufzeiten folgen, in Emby gesetzte Namen bleiben, ein zweiter Scan ohne Änderung speichert nichts neu.

Verworfen: `ForceUpdate` bei jedem Scan. Das überschreibt die Arbeit des Administrators und schreibt bei jedem Scan jedes Video.

## 2026-12-23: API-Antworten überstehen ein Update, ein Ausfall kostet keine Wartezeit (2.1.1.9)

Problem: Nach jedem Plugin-Update löschte das Plugin alle gespeicherten API-Antworten und las sofort alles neu. Fiel die API gerade dann aus, fehlte jede Rückfallebene. Bei einem Ausfall wartete jede Anfrage dreimal bis zu 30 Sekunden, und eine Playlist konnte ab Seite zwei aus einer älteren Antwort weiterlaufen als Seite eins.

Entscheidung:
- Ein Update löscht nur noch die Unterordner im Zwischenspeicher, deren Format sich mit der Version ändern kann. Die API-Antworten bleiben. Der Scan nach dem Update startet nach zwei Minuten und läuft einmal.
- Nach drei Fehlschlägen mit demselben Schlüssel antwortet das Plugin 60 Sekunden lang sofort mit dem Fehler. Suchen zählen für sich, sie haben seit Juni 2026 ein eigenes Tageskontingent. Verweigert YouTube nur eine einzelne Liste (HTTP 403 bei einer privaten Playlist), zählt das nicht mit.
- Der Dateiname einer gespeicherten Antwort enthält den API-Schlüssel nicht mehr. Nach einem Wechsel des Schlüssels und zurück war die Datei des ersten Schlüssels sonst älter als der Bestand in Emby, und neuere Videos gingen verloren.
- Liegt die Zeit einer Datei in der Zukunft, weil die Uhr des Servers falsch ging, gilt sie als älteste erlaubte Antwort und nicht mehr als neueste.
- Eine spätere Seite darf nicht älter sein als die erste.
- Fehler der API stehen mit Grund und HTTP-Status im Log, höchstens alle 15 Minuten je Grund.

Folge: Antworten, die eine ältere Version gespeichert hat, findet 2.1.1.9 unter dem neuen Namen nicht. Der erste Scan nach diesem einen Update liest alles neu, wie bisher nach jedem Update.

Belege: 4.11.0.27 und 4.11.0.20, Update zwischen zwei Versionen mit den neuen Dateinamen: Alle 26 gespeicherten Antworten bleiben. Der Scan beginnt 170 Sekunden nach dem Start, kostet sechs API-Abrufe und verliert keinen Eintrag. Ein Server-Stopp 0,3 oder 1,5 Sekunden nach Beginn des Scans löscht ebenfalls nichts.

Verworfen: Alle Antworten beim Update verfallen lassen, damit neue Felder ankommen. Die Antworten enthalten das vollständige JSON von YouTube, eine neue Version liest daraus einfach mehr.

## 2026-12-23: Playlist-Abgleich: eine Einheit je Lauf, nur die eine Playlist wird gefüllt (2.1.1.9)

Problem: Der Abgleich der automatisch aktualisierten Playlists las alle Seiten und löste bei jeder Änderung einen vollen Kanal-Scan aus. Bei einem Intervall von einer Minute sind das bei langen Playlists rechnerisch bis zu 7.200 Einheiten am Tag, das Tageskontingent hat 10.000. Scheiterte der Scan, galt die Änderung trotzdem als übernommen.

Entscheidung: Der Abgleich liest die ersten 50 Einträge und die Gesamtzahl, eine Einheit. Geändert hat sich die Playlist, wenn eins von beiden abweicht. Dann wird nur ihr Ordner gefüllt. Fehlt der Ordner, weil die Playlist leer war, liest das Plugin zuerst die Wurzel und füllt ihn danach. Gemerkt wird der neue Stand erst, wenn das geklappt hat. Gibt es danach immer noch keinen Ordner, gilt die Änderung als gesehen, sonst läse jeder Lauf die Wurzel neu. Die Kopie der Playlist in einem persönlichen Ordner zählt nicht mit: Nach einer abgelaufenen Google-Anmeldung scheitert sie jedes Mal.

Folge: Tauscht jemand hinter Platz 50 einen Eintrag gegen einen anderen, bemerkt das erst der nächste Kanal-Scan.

Belege: 4.11.0.27, Intervall eine Minute: neuer Eintrag am Ende, entfernter erster Eintrag und geleerte Playlist sind nach spätestens einem Lauf in Emby. Die wieder gefüllte Playlist kommt im selben Lauf mit ihren Videos zurück.

## 2026-12-23: Live-Erkennung liest den Seitenbaum, Live-Ordner nur mit dem YouTube-Player (2.1.1.9)

Problem: Das Plugin fand keine laufenden Streams mehr. Auf Elias' Server steht im Log seit dem 28.11. bei jeder Prüfung „0 live/upcoming ids“, obwohl zum Beispiel @LofiGirl 22 laufende Streams zeigt.

Ursache: Die Suche nach Textmustern erwartete `thumbnailOverlayTimeStatusRenderer`. YouTube liefert auf `/streams` inzwischen `lockupViewModel` mit `contentId` und einem `thumbnailBadgeViewModel`. Beim alten Aufbau ordnete das Muster ein Abzeichen außerdem gern dem Nachbarvideo zu.

Entscheidung:
- `ReadLiveIds` liest die eingebetteten Seitendaten als JSON-Baum. Ein Abzeichen gehört zu dem Eintrag, der es umschließt. Beide Formen werden erkannt. Für angekündigte Streams gibt es kein eigenes Kennzeichen, dort zählt ein Text ohne Ziffern. Falsche Kandidaten sind harmlos, weil `videos.list` entscheidet.
- Eine Seite ohne lesbare Daten ist eine fehlende Antwort, der Live-Ordner bleibt dann stehen.
- Mit dem Emby-Player (`DirectPlaybackEnabled`) gibt es keinen Live-Ordner. Diese Wiedergabe lehnt laufende und angekündigte Streams ab, jeder Eintrag darin endete mit einer Fehlermeldung. Die Einstellungsseite nennt das.
- Laufende Streams in „Trending“ und den Kategorien tragen das Live-Zeichen, auch wenn die Liste keine Stream-Details mitliefert.
- Angekündigte Streams und Premieren heißen „🕒 UPCOMING: …“, bisher stand auch dort „🔴 LIVE: …“.

Belege: Mit echtem YouTube am 23.12. in einem Wegwerf-Emby 4.11.0.27: @LofiGirl 22 laufende Streams, @NASA 2, @NASASpaceflight 3 laufende und 1 angekündigter. Der Live-Ordner enthält jeweils genau die IDs der Seite, kein normales Video ist als live markiert, das alte Muster fand 0. Im Nachbau mit beiden Seitenformen auf 4.11.0.27: Der Ordner erscheint, übersteht eine gesperrte Seite und verschwindet nach dem Ende.

Verworfen:
- Das Textmuster nur auf die neuen Namen umstellen: Welche ID im Text neben einem Abzeichen steht, wechselt je Eintrag.
- Die Suche der API (`eventType=live`): je Kanal und Abfrage einer der 100 Suchaufrufe, die YouTube am Tag erlaubt.
- Die direkte Wiedergabe auf laufende Streams ausweiten: eine neue Funktion, über die Elias entscheidet.

## 2026-12-23: Upload-Wächter füllt neue Ordner und wartet auf Aufzeichnungen (2.1.1.9)

Problem: Der erste Short eines Kanals und der erste Livestream brauchten einen Ordner, den es noch nicht gab. Der Wächter gab nach etwa einer Stunde auf, der Short kam erst mit dem täglichen Scan. Die Aufzeichnung eines Livestreams und eine Premiere fehlten ebenso bis zum nächsten Scan.

Entscheidung:
- Der Wächter füllt alle Ordner eines Kanals, die Kanalliste zuletzt, weil sie den Live-Ordner beenden kann. Findet er danach einen neuen Unterordner, füllt er auch den.
- Ein Stream oder eine Premiere bleibt vorgemerkt, auch wenn die Ankündigung älter ist als die erste Feed-Runde. Geprüft wird 30 Minuten nach dem angekündigten Beginn und dann alle 30 Minuten, höchstens 48-mal. Gibt es Live-Ordner, kommt die erste Prüfung schon fünf Minuten nach dem Beginn, damit dort „LIVE“ steht. Fehlt ein Stream in den Listen, wurde er abgesagt, dann gelten die gewöhnlichen sechs Versuche.
- Streams, die rund um die Uhr laufen, verfolgt der Wächter nicht. Alle 30 Minuten nachzusehen kostet bei einem Kanal wie @LofiGirl rechnerisch rund 200 Einheiten am Tag, und eine Aufzeichnung kommt dort so gut wie nie.
- Antwortet YouTube beim Füllen nicht, versucht er es alle 32 Minuten weiter, bis zu 50-mal.
- Die erste Runde beginnt drei Minuten nach dem Start.

Zu den Feeds: Seit dem 12.12. antworten YouTubes RSS-Feeds an vielen Morgen mit HTTP 503. Geprüft am 23.12. vom Server aus: Dieselbe Adresse wechselt innerhalb von zwei Minuten zwischen 200 und 503, mit jeder Kennung des Clients und mit beiden Adressformen. Das liegt bei YouTube und trifft in solchen Zeiten einen Teil der Anfragen. Wie lange der Wächter dann pausiert, regelt der Eintrag zu 2.1.1.8. Eine Runde, die dafür abbricht, setzt die nächste hinter dem letzten Feed fort. Vorher fing jede wieder beim ersten an, und die hinteren Kanäle kamen während eines halben Ausfalls nie an die Reihe.

Belege: 4.11.0.27, 4.11.0.20 und 4.10.3.0, je Szenario auf mindestens einer Version: neue Videos (8 Einheiten für zwei), erster Short in neuem Ordner (2 Einheiten), Aufzeichnung nach Stream und Premiere, Ausfall der API während des Füllens. Keine Marke verloren.

Verworfen:
- In derselben Runde sofort wiederholen: verdoppelt die Anfragen genau dann, wenn YouTube überlastet ist.
- Während des Ausfalls die API fragen: bei 15 Kanälen 60 Einheiten je Stunde und Prüfung alle 15 Minuten. Möglich, aber eine Entscheidung über das Kontingent.

## 2026-12-23: Startseite: Eine vom Nutzer entfernte Kanalzeile bleibt weg (2.1.1.9)

Problem: Entfernt ein Nutzer eine Kanalzeile von seiner Startseite, legt der nächste Abgleich sie wieder an.

Ursache: Der Abgleich verglich nur gewünschte und vorhandene Zeilen. Ob eine fehlende Zeile neu ist oder entfernt wurde, konnte er nicht unterscheiden.

Entscheidung:
- `youtube-home-rows.json` im Datenordner des Plugins hält je Nutzer fest, welche Zeilen das Plugin angelegt hat. Fehlt eine davon auf der Startseite, hat der Nutzer sie entfernt, und das Plugin legt sie nicht neu an. Das Log nennt das einmal je Serverlauf und Nutzer.
- Zeilen neuer Kanäle kommen weiter hinzu. Zeilen, die das Plugin selbst löscht (Kanal entfernt, Zugriff entzogen), streicht es vorher aus der Liste. Kommt der Kanal zurück, kommt auch seine Zeile zurück, außer der Nutzer hatte sie entfernt.
- Wird „Show saved channels on Home“ aus- und wieder eingeschaltet, bekommen alle Nutzer alle Zeilen zurück. Das gilt auch, wenn das schneller geht als der Abgleich.
- Ist die Datei beschädigt, beginnt die Liste neu, und entfernte Zeilen kommen einmal zurück. Ist sie nicht lesbar, ändert der Abgleich nichts. Lässt sie sich nicht schreiben, löscht das Plugin keine eigene Zeile, denn die sähe später aus wie vom Nutzer entfernt.

Direkt nach dem Update gibt es noch keine Liste. Eine Zeile, die kurz vorher entfernt wurde, kommt deshalb höchstens noch einmal zurück.

Belege: Vorher war eine entfernte Zeile nach dem nächsten Abgleich wieder da (4.11.0.27). Mit dem Fix bleibt sie auf 4.10.3.0, 4.11.0.20 und 4.11.0.27 weg, und andere Nutzer behalten sie. Geprüft sind auch neuer Kanal, entfernter und wieder hinzugefügter Kanal, entzogener und zurückgegebener Zugriff, aus- und eingeschaltete Option. Auf 4.11.0.27 kommen dazu: Entfernen im echten Web-Client, Neustart, beschädigte Datei.

Verworfen:
- Eine Zeile vor dem Anlegen eintragen: Nach einem Absturz dazwischen sieht sie aus wie entfernt und kommt nie.
- Die Liste vergessen, sobald die Startseite eines Nutzers leer ist: Wer alle Zeilen löscht, bekommt die Kanalzeilen sofort wieder.
- Eine Oberfläche, mit der jeder Nutzer einzelne Zeilen zurückholt: Das wäre eine neue Einstellung für einen seltenen Fall.

## 2026-12-23: Einstellungsseite speichert nur fertige und geänderte Felder (2.1.1.9)

Problem:
- Die Seite speicherte 600 ms nach jedem Tastendruck alle Felder. Beim Tippen von „120“ kamen 1, 12 und 120 an, ein leeres Zahlenfeld speicherte 50. Ein geleerter API-Schlüssel löschte im Versuch innerhalb einer Sekunde alle 77 Videos aus Emby. Ein halb getippter Schlüssel, den YouTube ablehnt, ersetzte die Videos eines Kanals durch einen Fehlerordner. Kommt der richtige Schlüssel zurück, legt Emby die Videos neu an, ohne Gesehen-Marken und Fortsetzen-Stellen.
- Ein älterer offener Tab setzte mit seiner nächsten Änderung alle Einstellungen auf seinen Stand zurück.
- Das kleine × entfernte einen Kanal ohne Rückfrage. Wer ihn wieder hinzufügt, bekommt neue Einträge ohne Marken.
- Lehnte der Server die OAuth-Client-ID ab, galten API-Schlüssel und Freigaben aus derselben Anfrage trotzdem.

Entscheidung:
- Text- und Zahlenfelder speichern beim Verlassen des Feldes oder mit Enter, Checkboxen und Auswahlfelder sofort. Leere oder ungültige Zahlen und unbrauchbare Schlüssel speichern nichts, der Grund steht am Feld.
- Wer API-Schlüssel, Client-ID oder Secret leert oder einen Eintrag entfernt, bestätigt das in Embys Dialog. Der Text nennt die Folgen.
- Eine offene Änderung wird beim Verlassen der Seite und beim Schließen oder Neuladen des Tabs noch gespeichert (`fetch` mit `keepalive`). Ein geleerter Schlüssel bleibt dabei erhalten, weil keine Rückfrage mehr möglich ist. Beim Wechsel in einen anderen Tab wartet ein angefangener Schlüssel.
- Die Seite schickt nur geänderte Felder. Zu den beiden Listen kommt der Stand mit, von dem sie ausging (`SavedItemsBase`, `WatchLaterPlaylistBase`). Der Server übernimmt daraus unter seiner Sperre nur, was hinzugekommen oder entfallen ist, und antwortet mit dem gespeicherten Stand.
- Bleibt die Antwort auf eine Speicherung aus, weiß die Seite nicht, was der Server davon hat. Bis zur nächsten Antwort gelten alle Einträge der Seite als hinzugefügt und die übrigen, die sie hatte, als entfernt. Vorher blieb ein Kanal gespeichert, den man nach der verlorenen Antwort wieder entfernt hatte.
- Der Server prüft alle Werte, bevor er den ersten setzt. Als API-Schlüssel lehnt er nur ab, was keiner sein kann: Leerzeichen, Steuerzeichen, Umlaute, Links, mehr als 256 Zeichen.
- Eine Region, die YouTube nicht kennt, zeigt die Seite an und lässt sie gespeichert. Bisher setzte schon das Öffnen der Seite sie zurück.

Belege: Die Seite in Chromium gegen 4.10.3.0, 4.11.0.20 und 4.11.0.27. Laden und Tippen speichern nichts, Verlassen, Enter und Tab genau einmal und nur dieses Feld. Zwei Tabs überschreiben sich nicht, Einträge aus beiden bleiben erhalten. Schließen des Tabs ergibt eine Speicherung und einen Scan (4.11.0.27). Eine gescheiterte Speicherung geht mit der nächsten Änderung hinaus. Dazu 10.000 zufällige Abläufe der Seite mit nachgebautem Browser, Uhr und Server. Fällt das Netz aus, weichen die Listen in 4 von 2.000 Abläufen ab, vorher in 18. In diesen vier kam die letzte Speicherung nie an, und die Seite sagt das.

Für Testversionen wichtig: Emby bildet das ETag der Plugin-Seiten aus der Versionsnummer. Zwei Builds mit derselben Nummer zeigen im Browser weiter die alte Seite (4.11.0.27 im Versuch, 4.10.3.0 und 4.11.0.20 am Code geprüft). Mit neuer Nummer kommen Seite und Skript zusammen neu.

Verworfen:
- Weiter alle Felder schicken und den Stand vorher neu laden: Zwischen Laden und Speichern kann ein anderer Tab schreiben, und beim Schließen des Tabs fehlt dafür die Zeit.
- Eigene Felder für hinzugefügte und entfernte Einträge: Eine ältere Plugin-Version ignoriert sie und meldet trotzdem Erfolg.
- Das Ereignis `change` für Zahlenfelder: Es kommt bei jedem Klick auf die Pfeile des Feldes.
- Einen angefangenen Schlüssel beim Tab-Wechsel speichern: Viele wechseln den Tab, um den Rest zu kopieren.
- Ein festes Schlüsselformat verlangen oder den Schlüssel beim Speichern bei YouTube prüfen: Google kann das Format ändern, und ohne Netz ließe sich kein Schlüssel speichern.

## 2026-12-23: Einstellungsseite: Der Browser füllt die Schlüsselfelder nicht mehr aus (2.1.1.9)

Problem: Hat Chrome die Anmeldung am Emby-Server gespeichert und sind die Felder leer, trägt er beim Öffnen der Seite das Kennwort als API-Schlüssel und den Benutzernamen als OAuth-Client-ID ein. Mit dieser Client-ID lehnte der Server danach jede Änderung der Seite ab.

Ursache: Die Schlüsselfelder sind Kennwortfelder mit `autocomplete="off"`. Chrome beachtet den Wert bei Kennwörtern nicht.

Entscheidung: API-Schlüssel und Client-Secret tragen `autocomplete="new-password"`. Dazu kommen an diesen Feldern, an der Client-ID und an den Feldern der persönlichen Seite die Kennzeichen, mit denen 1Password, LastPass, Bitwarden und Dashlane ein Feld auslassen. Außerdem zählt eine Eingabe nur noch, wenn das Feld den Fokus hat. Was ein Programm von selbst einträgt, wird nie gespeichert.

Belege: Chrome 159 mit gespeicherter Anmeldung unter `http://127.0.0.1`: vorher beide Felder gefüllt, nachher keines. Unter einer `http`-Adresse im LAN und bei schon gespeichertem Schlüssel füllt Chrome beim Öffnen auch vorher nichts aus. Firefox, Safari und die Passwort-Manager selbst sind ungetestet.

Verworfen: Textfelder, deren Inhalt CSS maskiert. Die Eigenschaft ist kein Standard, und der Browser behandelt den Schlüssel dann wie gewöhnlichen Text.

## 2026-12-23: Links werden zu Handle oder ID, „WLAN“ und „OLED TV“ sind Suchbegriffe (2.1.1.9)

Problem: Ein eingefügter Link (`https://www.youtube.com/@name`, `/channel/UC…`, `playlist?list=…`, `youtu.be`) landete als Suche nach seinem eigenen Text in der Liste. Eine Suche verbraucht je Seite einen der 100 Suchaufrufe, die YouTube am Tag erlaubt, und findet den Kanal nicht. Umgekehrt lehnte das Plugin „WLAN“, „OLED TV“ und „UCLA basketball“ als private oder kaputte ID ab, und „PLC“ galt als Playlist. Keiner dieser Einträge ergab einen Ordner.

Ursache: Seite und Server prüften nur die ersten zwei Buchstaben.

Entscheidung:
- Als ID zählt nur ein Text aus ID-Zeichen mit mindestens 18 Zeichen, so lang sind die kürzesten Playlist-IDs (`PL` und 16 Stellen). Alles Kürzere ist eine Suche. „WL“ allein bleibt privat. Dieselbe Regel steht in `YouTubeChannel.State.cs` und auf der Seite.
- Die Seite holt Handle, Kanal-ID oder Playlist-ID aus Links von youtube.com (auch `m.` und `music.`) und youtu.be. Links ohne Kanal oder Playlist, Mixe, private Listen und die alten Formen `/c/` und `/user/` lehnt sie mit einem Hinweis am Feld ab. Der Text bleibt zum Verbessern stehen.
- Handles stehen unabhängig von Groß- und Kleinschreibung nur einmal in der Liste.

Folgen: Begriffe wie „OLED TV“, die schon gespeichert sind und bisher nichts bewirkten, werden mit dem Update zu Suchordnern und verbrauchen je Seite einen Suchaufruf. Schon gespeicherte Links bleiben Suchen, bis man sie entfernt und neu einfügt.

Belege: 40 Eingaben auf der Seite unter 4.11.0.27, darunter alle genannten Linkformen, zehn davon auch unter 4.11.0.20 und 4.10.3.0. Auf dem Server (4.11.0.27) ergeben „WLAN“, „OLED“, „OLED TV“, „PLC“ und „UCLA basketball“ je einen Suchordner. „WL“ und zu kurze `UC`-IDs überspringt er weiter.

Verworfen:
- Alte Links mit `/c/` selbst auflösen: Dafür gibt es in der API nur die Suche, und deren Treffer kann ein anderer Kanal sein.
- Wörter wie „WLAN“ in eine Ausnahmeliste schreiben: Das nächste Wort mit diesen Anfangsbuchstaben fehlt darin.

## 2026-12-23: Hinweistexte der Einstellungsseite nennen das wirkliche Verhalten (2.1.1.9)

Problem: Sechs Texte beschrieben etwas anderes als das, was Code und Testserver tun.

Entscheidung: Diese Aussagen waren falsch und sind berichtigt.
- Über 1080p: Ohne Emby 4.11 oder ohne Entpacken auf der GPU bleibt die Wiedergabe bei 1080p. Der alte Text kündigte Stocken an.
- Trending: Das Plugin hat keinen eigenen Zeitgeber. Neue Inhalte kommen mit Embys Kanalaktualisierung (ab Werk täglich), YouTube wird höchstens alle sechs Stunden gefragt.
- Shorts aus: Die Shorts werden aus Emby gelöscht. Nach dem Einschalten sind sie neu da, ohne Gesehen-Marken.
- Sortierung: Sie bestimmt, welche Videos geladen werden. Die Reihenfolge im Ordner macht Emby.
- Höchstzahl: Sie gilt je Ordner, also getrennt für Videos und Shorts eines Kanals.
- Anleitung zur Google-Anmeldung: Es gibt keinen Knopf zum Speichern.

Belege: 4.11.0.27. Mit Höchstzahl 3 zeigt ein Kanal 3 Videos und 3 Shorts. Nach dem Aus- und Einschalten der Shorts fehlen ihre Marken. Emby Web fragt die Ordner nach Namen sortiert ab, auch wenn „View count“ gewählt ist.

Verworfen: Das Verhalten an die alten Texte anpassen. Das wären neue Funktionen, falsch war nur die Beschreibung.

## 2026-12-23: Iframe-Modus: `playbackmanager.js` bekommt keinen Cache-Token (2.1.1.9)

Problem: Bei ausgeschaltetem Emby-Player (`DirectPlaybackEnabled=false`) führte der Web-Client zwei Playback-Manager. Das traf alle Medien. Beim Springen ging die Fortschrittsmeldung doppelt hinaus. Beim Schließen oder Neuladen des Tabs kam keine Stopp-Meldung. Nach dem Start eines anderen Titels lief das Video nach „Zurück“ weiter und meldete weiter Positionen.

Ursache: Das Plugin hängte seinen Cache-Token auch an den Import von `playbackmanager.js` in `app.js`. Embys Modul-Lader unterscheidet Module nach ihrer Adresse. Andere Module laden die Datei ohne Token, also entstanden zwei Instanzen an denselben Playern.

Entscheidung: Der Import bleibt, wie Emby ihn schreibt, denn `playbackmanager.js` ist kein Player-Import. Für `plugin.js`, `plugin_webview.js` und `videoosd.js` gilt die Token-Regel unverändert.

Belege: Lokaler Film im echten Web-Client auf 4.11.0.20 und 4.11.0.27, vorher und nachher, auf 4.10.3.0 nachher. Vorher zwei Adressen für das Modul und beim Schließen des Tabs keine Meldung, nachher eine Adresse und eine Stopp-Meldung mit der richtigen Stelle. Nach einem Titelwechsel endet die Wiedergabe mit „Zurück“. Clients mit alten Dateien im Zwischenspeicher spielen und speichern weiter. „Zurück“, Stopp, Qualitätswechsel und der nächste Titel speicherten die Stelle auch vorher richtig, das Fortsetzen war also nur in den genannten Fällen kaputt.

Verworfen: Unter der Adresse mit Token eine kleine Datei ausliefern, die das Modul ohne Token weiterreicht. Das gepatchte `app.js` geht immer mit `no-store` hinaus, nach dem nächsten Laden fragt niemand mehr nach der alten Adresse.

## 2026-12-23: Iframe-Modus: YouTube-Videos melden beim Stopp ihre Stelle, die Patches für WebView und OSD greifen wieder (2.1.1.9)

Problem:
- Nach „Zurück“ aus einem YouTube-Video bekam Emby keine Stopp-Meldung, hielt es für laufend und überschrieb die Stelle alle zehn Sekunden mit Position 0. Im Versuch waren von 302 s nach 45 Sekunden noch 12 s übrig.
- Geräte mit dem WebView-Player (iOS, Android, webOS, Tizen) bekamen Embys unveränderten Player. Mit „Video unter der Oberfläche“ lief ein YouTube-Video nach „Zurück“ im Hintergrund weiter.

Ursache:
- Emby bricht vor jedem Stopp das Abspiel-Signal ab. Der Abbruch-Handler des Plugins baute den Player dabei schon ab, ohne „stopped“ auszulösen. Nach der Stelle fragt Emby erst nach dem Abbau, dann war sie 0.
- Die Textanker für `videoosd.js` und `plugin_webview.js` schlossen Stellen ein, die Emby geändert hat. Sie passten auf keine der fünf geprüften Versionen.

Entscheidung:
- Der Abbruch-Handler bricht nur noch einen Start ab, der noch nicht läuft. Das Plugin merkt sich die Stelle vor dem Abbau. Solange YouTube noch lädt oder Werbung zeigt, gilt die gewünschte Startstelle, damit ein früher Abbruch den Fortsetzpunkt nicht löscht.
- Die Anker enden vor den Stellen, in denen sich die Versionen unterscheiden. Eine unbekannte Form bleibt unverändert.

Belege: Alle Muster passen auf die Web-Dateien von 4.10.3.0 und 4.11.0.20, .24, .26 und .27, die gepatchten Dateien sind gültiges JavaScript. Im Web-Client auf 4.10.3.0, 4.11.0.20 und 4.11.0.27 mit nachgebauter iframe-API kommt nach „Zurück“ eine Stopp-Meldung mit 302 s, mit dem normalen und mit dem WebView-Player. Ein Abbruch während des Starts behält die gespeicherten 120 s. Am Ende eines Videos steht die Gesehen-Marke.

Offen: Echtes YouTube und echte iOS-, Android-, webOS- und Tizen-Geräte sind ungetestet. Der WebView-Player lief in Chromium.

Verworfen: Immer die Startstelle melden, bis der Player sie erreicht hat. Springt jemand vorher zurück, wird eine falsche Stelle gespeichert.

## 2026-12-23: Diagnose-Endpunkt nur für Angemeldete, keine falschen „missing“-Zeilen (2.1.1.9)

Problem: `ytdiag.js` schrieb den Parameter `m` ungeprüft ins Log. Mit `%0A` darin konnte jeder, der den Server erreicht, ganze Logzeilen fälschen, über `X-Emby-Client` an `app.js` ebenso. Außerdem meldete das Log fehlende Patches, obwohl alles gepatcht war: auf 4.11.0.27 zwei Zeilen zu PlaybackInfo bei jedem Start und Zeilen zu `serviceworker-app.js`, sobald ein Browser die Datei lädt.

Entscheidung:
- Diagnosemeldungen zählen nur mit gültigem Nutzer-Token, das der Player als Kopfzeile schickt. Alle anderen bekommen wie bisher eine leere Antwort. Tabs, die noch den alten Player geladen haben, schreiben deshalb bis zum Neuladen keine Zeilen.
- Alle Werte aus der Anfrage verlieren Steuer-, Format- und Umbruchzeichen und werden gekürzt.
- Die Zeile zu PlaybackInfo erscheint erst, wenn keiner der bekannten Anfragenamen passt. `app.js` wird am ganzen Dateinamen erkannt. Ein fehlendes Muster steht einmal je Serverlauf im Log.

Belege: 4.11.0.27: Vorher ließen sich beide Fälschungen ohne Anmeldung ins Log schreiben. Nachher bleiben Anfragen ohne oder mit falschem Token ohne Zeile, der Text angemeldeter Nutzer steht gekürzt in einer Zeile. Beim Start steht auf 4.10.3.0, 4.11.0.20 und 4.11.0.27 nur noch „Playback intent interceptor installed (2 patches)“.

Verworfen: Das Token in der Adresse mitschicken. Adressen landen in den Protokollen von Emby und vorgeschalteten Proxys.

## 2026-12-23: Untertitel: Eine unpassende Stelle kostet nur noch sich selbst, Quelle bis 16 MiB (2.1.1.9)

Problem: Ein Text wie „<3“, ein unbekanntes Tag, ein „-->“ im Text, ein Steuerzeichen oder ein leerer Cue ließ die ganze Untertitelspur wegfallen. Im Versuch mit 25 Spuren aus ungewöhnlichem, aber brauchbarem Material (Emojis, einzelne Surrogate, Nullbytes, BOM, Entities, RTL, sehr lange Zeilen, überlappende automatische Untertitel) kamen 7 an. Automatische Untertitel von Videos über etwa 5 h fehlten immer, im Versuch mit 4 h waren sie da, mit 6 h und 11 h fehlten sie.

Ursache: `YouTubeCaptionNormalizer` prüfte die Datei als Ganzes und lehnte sie bei der ersten Abweichung ab. Die Quelle durfte höchstens 2 MiB groß sein. Automatische Untertitel tragen für jedes Wort eine Zeit und brauchen rund 0,5 MiB je Stunde.

Entscheidung:
- Der Normalisierer liest zeilenweise. Eine Stelle, die nicht passt, wird bereinigt oder als Text übernommen; ein Cue mit unlesbarer oder verdrehter Zeit entfällt allein. Bekannte Tags werden entfernt, alles andere mit „<“ bleibt sichtbarer Text. „-->“ im Text wird zu „->“, weil SRT- und VTT-Leser es sonst für eine Zeitzeile halten.
- Der Schutz bleibt: Dateien ohne `WEBVTT`-Kopf und mit `X-TIMESTAMP-MAP` (andere Zeitbasis) werden abgelehnt. Geschrieben wird immer eigenes VTT mit geprüften Zeiten, maskiertem Text und ohne Steuerzeichen, STYLE- und REGION-Blöcke. Ein Cue hat höchstens 4096 Zeichen.
- Die Quelle darf 16 MiB groß sein, dafür erlaubt `YouTubeDirectHttp` bei Untertiteln dieselbe Grenze wie bei Segmentlisten. Gespeichert werden weiter höchstens 2 MiB, mehr nimmt `YouTubeSubtitleDelivery` nicht an.
- Die 10-ms-Cues, mit denen YouTube die fertige Zeile zwischen zwei Fenstern wiederholt, gehen im vorigen Cue auf. Reicht das nicht, fällt die doppelte erste Zeile der Zwei-Zeilen-Fenster weg. Erst danach wird am Ende gekürzt, mit einer Logzeile.

Belege: Emby 4.11.0.27, 4.11.0.20 und 4.10.3.0: alle 25 Spuren vorhanden, fünf fremde Inhalte (HTML, JSON, `X-TIMESTAMP-MAP`, leere Antwort, Datenmüll) weiter abgelehnt. Text in VTT, SRT und eingebrannt richtig (Bilder geprüft, auch nach einem Sprung). Automatische Untertitel mit 4, 6 und 11 h ergeben gespeichert 0,5, 0,7 und 1,4 MiB. Emojis erscheinen eingebrannt weiter als Kästchen, weil Embys einzige Schrift keine enthält.

Verworfen:
- Nur die gemeldeten Fälle erlauben: Das nächste ungewöhnliche Zeichen verwirft die Spur wieder.
- Die Datei ungeprüft durchreichen: Stilblöcke, Steuerzeichen und fremde Zeitbasen gelangen dann zu Emby und libass.
- Doppelte Zeilen immer entfernen: Das ändert das Bild der automatischen Untertitel bei jedem Video, nötig ist es nur bei sehr langen.

## 2026-12-23: Untertitel: Der Start wartet höchstens 2,5 s, späte Spuren kommen nach (2.1.1.9)

Problem: Der Start wartete auf alle Untertiteldateien. Mit 6 s je Datei dauerte PlaybackInfo im Versuch 10,7 s, die Grenze lag bei 20 s.

Entscheidung:
- Die Dateien laden ab der fertigen Auflösung neben der übrigen Vorbereitung. PlaybackInfo wartet bis 2,5 s nach der Auflösung. Was dann da ist, steht geprüft in der Auswahl.
- Für den Rest steht eine leere VTT-Datei in der Auswahl, weil Emby und ffmpeg eine vorhandene Datei brauchen. Kommt die echte Datei, wechselt der Pfad der Spur im selben `MediaSourceInfo`. Emby hält genau dieses Objekt fünf Minuten und während der laufenden Wiedergabe, spätere Auswahl und Sprünge sehen den neuen Pfad. Eine Spur, die nicht zu laden ist, verschwindet wieder.
- Wählt jemand eine Spur, die noch lädt, wartet dieser eine Abruf bis zu 8 s auf genau diese Datei. ffmpeg liest sie nur beim Start.
- Höchstens zwei Abrufe laufen serverweit nebeneinander, die gewählte Spur wird vorgezogen. Zwei der vier Verbindungen des Clients bleiben für Master und Playlists.
- Trailer bieten keine Untertitel an und laden sie nicht mehr.

Belege: 4.11.0.27, 4.11.0.20, 4.10.3.0: Start mit langsamen Untertiteln 2,5 bis 2,8 s. Die Auswahl einer noch ladenden Spur wartet, bis die Datei da ist (im Versuch 1,8 bis 7,8 s); der Text ist danach eingebrannt, auch nach einem Sprung. Eine Spur, die nie ankommt, ist nach ihrer Frist aus der Liste.

Verworfen:
- Untertitel über eine eigene lokale Adresse ausliefern: Eingebrannt wird mit dem Filter `subtitles` von libass, der eine Datei braucht. Einbrennen ist auf den Clients der einzige Weg, der Text zeigt.
- Späte Spuren erst beim nächsten PlaybackInfo anbieten: Emby gibt fünf Minuten lang die alte MediaSource aus, die Spuren fehlen so lange.
- Dieselbe Datei nachträglich überschreiben: ffmpeg und Embys Umwandlung können sie halb geschrieben lesen, und der Hash im Dateinamen stimmt nicht mehr.
- Erst bei der Auswahl laden: Jede Auswahl wartet dann auf YouTube, und kaputte Spuren stehen im Menü.

## 2026-12-23: Untertitel: Reihenfolge, Beschriftung, zweite Spur je Sprache und voller Zwischenspeicher (2.1.1.9)

Problem:
- Bei mehr als 32 Spuren wurde alphabetisch abgeschnitten. Von 79 Sprachen blieben „afr“ bis „heb“, Deutsch und Englisch fehlten teilweise.
- Von zwei manuellen Spuren einer Sprache („English“ und „English (UK)“, „Deutsch - Kommentar“) blieb nur die erste.
- „(manuell)“ und „(automatisch)“ sahen alle Nutzer deutsch, dazu stand bei automatischen Spuren YouTubes eigenes „(auto-generated)“ doppelt.
- War der Zwischenspeicher voll (512 Dateien oder 128 MiB), kam bis zum Ablauf der 12 h keine neue Spur mehr hinzu.

Entscheidung:
- Vorn stehen die gesprochene Sprache (Originalton, sonst die Sprache der automatischen Transkription), die Oberflächen- und die Metadatensprache des Servers und Englisch, je Sprache manuell vor automatisch. Dann folgen die übrigen nach Alphabet. Die Reihenfolge gilt für die Grenze von 32, für das Laden und für die Liste.
- Eine zweite Spur trägt bei YouTube eine eigene Kennung (`vssId` „.en.<id>“) und ihren Namen in der Adresse. Sie gehört jetzt zum Schlüssel. Die Spur ohne Kennung behält Schlüssel und Index.
- Die Zusätze sind deutsch, wenn die Oberfläche des Servers deutsch ist, sonst „(manual)“ und „(auto-generated)“. Kein Code prüft auf diese Texte. Dasselbe gilt für den Namen der Quelle („YouTube Auto (adaptive up to 1080p)“) und für „(auto-dubbed)“ an Tonspuren, beide waren überall deutsch.
- Ist der Zwischenspeicher voll, gehen zuerst abgelaufene, dann die am längsten unbenutzten Dateien. Geschützt sind Videos in einer Sitzung und Dateien, die in den letzten 10 Minuten benutzt wurden. Sind die Sitzungen nicht lesbar, gehen nur abgelaufene Dateien. Fremde Dateien bleiben liegen.
- Eine unbrauchbare Spur in der Player-Antwort wird übersprungen. Vorher scheiterte das ganze Video.

Belege: 4.11.0.27: Bei 79 Sprachen stehen die gesprochene Sprache und Englisch vorn, auf einem deutschen Server Deutsch, auf einem französischen Französisch. Der Webplayer listet „Deutsch“, „Deutsch - Kommentar“, „English“, „English (UK)“ und die automatische Spur unterscheidbar, die Auswahl brennt den richtigen Text ein. Liegen 512 Dateien anderer Videos im Zwischenspeicher, wird die neue Spur gespeichert, und das laufende Video behält seine Datei.

Verworfen:
- Die Grenze von 32 anheben: Jede Spur ist ein Abruf bei YouTube, und das Menü wird unbenutzbar.
- Den Zwischenspeicher vergrößern oder die 12 h verkürzen: verschiebt die Sperre nur oder löscht Dateien laufender Videos.
- Beschriftung je Nutzer: Emby hält eine MediaSource je Video für alle Nutzer.
- Zweite Spuren durchnummerieren: Der Index muss gleich bleiben, wenn YouTube Spuren ergänzt oder entfernt.

## 2026-12-23: Untertitel: Eine doppelt gelieferte Zeile steht nur einmal im Bild (2.1.1.9)

Problem: YouTube liefert manche gestalteten manuellen Spuren doppelt. In einem Video waren 1234 von 2468 englischen und 904 von 1808 deutschen Einträgen Zeichen für Zeichen gleich, jeweils direkt hintereinander. Eingebrannt standen beide übereinander im Bild.

Entscheidung: `YouTubeCaptionNormalizer` übernimmt einen Eintrag mit gleicher Zeit und gleichem Text nur einmal. Derselbe Satz zu einer anderen Zeit bleibt, er kann zweimal gesprochen sein.

Belege: Der Anfang der echten Spur im Nachbau: auf allen drei Versionen steht jede Zeile einmal in der Datei, mit 2.1.1.7 doppelt. Eingebrannt auf 4.11.0.27 bleiben zwei verschiedene Zeilen zur selben Zeit beide sichtbar.

Verworfen: Nur den Text vergleichen. In der deutschen Spur fielen dann fünf Zeilen weg, die wirklich wiederholt werden.

## 2026-12-23: Kapitel aus der Beschreibung lesen die üblichen Schreibweisen (2.1.1.9)

Problem: „00:00 - 00:54 Intro“ ergab den Titel „00:54 Intro“, „00:00 – Intro (00:54)“ behielt die Endzeit. Nummerierte Listen und Zeiten am Zeilenende wurden nicht erkannt. Von 50 üblichen Schreibweisen waren 6 richtig.

Entscheidung: Ein neuer Leser erkennt die Zeit am Anfang oder am Ende der Zeile, Bereiche mit Strich, Pfeil, „to“ oder „bis“, Klammern, Aufzählungszeichen, Nummern und h:mm:ss. Endzeiten und Links gehören nicht zum Titel. Es gelten YouTubes Regeln: erstes Kapitel bei 0:00, mindestens drei, aufsteigend, jedes mindestens zehn Sekunden. Jede Zeile mit 0:00 wird als möglicher Anfang geprüft, damit eine Uhrzeit davor („live um 20:00“) nicht stört. Mehr als fünf Textzeilen zwischen zwei Marken beenden die Liste. Eine Zeile mit HTML-Klammern macht die Liste ungültig.

Hinter anderem Text oder einer Leerzeile sind „19:00 Uhr auf Twitch“, „7:00 PM“ und eine Zeit ohne Titel Termine. Mitten in der Liste sind sie Kapitel („3:20 Uhr ausbauen“ bei einem Uhrmacher). Passt hinter einer Leerzeile eine Zeit nicht mehr in die Reihe, endet die Liste dort. Vorher fielen dann alle Kapitel weg.

Belege: 50 von 50 Schreibweisen in Emby 4.11.0.27 richtig. Offline 96 von 96 Fällen, darunter Beschreibungen, die keine Kapitel ergeben dürfen. Der ungünstigste Fall (32.768 Zeichen) braucht 6 ms.

Verworfen:
- Nur die Bereichsschreibweise ergänzen: Die Fälle mit Nummern und Zeit am Ende blieben falsch.
- Listen ohne 0:00 oder mit kürzeren Abschnitten annehmen: YouTube zeigt dort selbst keine Kapitel, oft sind es Zeitangaben anderer Art.
- Uhrzeiten überall ablehnen: „1:30 PM Modi …“ und „3:20 Uhr ausbauen“ sind Kapitel.

## 2026-12-23: Kapitel: Abfragen schreiben nicht mehr in die Datenbank, der Speicher verdrängt nach Alter (2.1.1.9)

Problem: Der Hook auf Embys DTO-Dienst speicherte fehlende Kapitel mitten im GET. Eine Liste mit 41 Videos und ProviderIds löste 41 Schreibzugriffe aus. Ab 4096 Videos nahm der Kapitelspeicher (`youtube-chapter-state`) still keine neuen Videos mehr auf.

Ursache: Emby lässt einen Schreiber erst zu, wenn alle Leseverbindungen zurück im Pool sind, und hält so lange auch neue Leser an. Lief gerade eine lange Abfrage, öffnete ein Video erst nach deren Ende (im Versuch 5,0 s). Verklemmen konnte sich das nicht: Der Hook läuft nach der Datenbankabfrage, einen laufenden `IDataContext` gibt es dort nicht.

Entscheidung:
- Die Antwort enthält die neuen Kapitel sofort. Gespeichert wird danach im Hintergrund, einer nach dem anderen. Vor dem Schreiben prüft der Hintergrundlauf die Regeln erneut (eigene, bearbeitete, gelöschte Kapitel).
- Der Hook greift nur, wenn die Abfrage Kapitel oder MediaSources anfordert. Listen bekommen keine Kapitel mehr, nach denen niemand gefragt hat.
- Ab 4096 Einträgen gehen die ältesten rund 10 % nach Schreibzeit der Datei, mit einer Logzeile. Beim Lesen wird nichts geschrieben. Die Kapitel der entfernten Einträge bleiben in der Bibliothek und werden nicht mehr aktualisiert.

Belege: 4.11.0.27: Öffnen während einer 5-s-Abfrage 7 ms statt 5,0 s. Liste mit ProviderIds 24 statt 74 ms, 67 statt 80 KB, keine Schreibzugriffe. Bei 4096 Einträgen wird gespeichert, 409 alte gehen. Bearbeitete und gelöschte Kapitel sowie Intro-Marken bleiben auf allen drei Versionen unangetastet.

Verworfen:
- Den laufenden `IDataContext` mitbenutzen: An dieser Stelle gibt es keinen.
- Kapitel nur in die Antwort schreiben und nie speichern: Nach 15 Minuten oder einem Neustart fehlen sie.
- Alter nach letztem Zugriff: Jeder Abruf müsste die Datei anfassen.

Offen: Der Hintergrundlauf wartet weiter auf lange Leser und hält in dieser Zeit neue Leser an. Das liegt an Embys Pool und trifft jeden Schreibzugriff von Emby genauso.

## 2026-12-23: Watch-Seite für Kapitel ist optional und lädt neben dem Player (2.1.1.9)

Problem: Die Watch-Seite liefert nur Kapitel. Ein 403 oder 429 auf ihr ließ die Wiedergabe scheitern („NoCompatibleStream“) und startete die serverweite Pause, auch das nächste Video lief nicht. Geladen wurde sie nach dem Player-Abruf, der Start wartete bis zu 4 s darauf. Seiten mit mehr als 20.000 JSON-Werten verloren ohne Hinweis alle Kapitel.

Entscheidung:
- `YouTubeWatchChapters` lädt die Seite gleichzeitig mit dem Besucher-Token, sobald der Startabstand diesen Start zulässt. Der Resolver kennt sie nicht mehr.
- PlaybackInfo wartet höchstens 0,5 s auf sie und nur, wenn das Video keine gespeicherten Kapitel hat. Später eintreffende Kapitel speichert der Hintergrundlauf, sie sind im nächsten PlaybackInfo und beim nächsten Öffnen da.
- 403 und 429 auf der Watch-Seite pausieren nur weitere Watch-Seiten: 5 Minuten, bei Wiederholung doppelt so lang, höchstens 60 Minuten, nach einem Erfolg wieder von vorn. Das Log nennt die Pause. Für Player und Besucher-Token bleibt die serverweite Pause, sie hält auch die Watch-Seite an.
- Eine geladene Seite gilt eine Stunde, eine ohne Kapitel oder ein Fehlschlag nur eine Minute. Danach lädt das nächste Öffnen die Seite im Hintergrund neu, solange die Videodaten frisch sind (15 Minuten) und keine Kapitel gespeichert sind. Beim Öffnen darauf sind sie da.
- Die Grenze liegt bei 400.000 JSON-Werten und 128 Ebenen, die Antwortgröße ist wie bisher vorher begrenzt. Eine Seite ohne den Datenblock `ytInitialData` steht im Log als nicht geladen. Vorher sah das aus wie ein Video ohne Kapitel.
- Die Seite kommt komprimiert (rund ein Viertel der Menge), weil sie neben der Startmessung lädt.
- Den Anfang der Seitendaten findet eine Textsuche. Das Suchmuster hatte 100 ms Zeit für die ganze Seite. Auf Elias' Server reichte das bei einer echten Seite einmal nicht, dann fehlten die Kapitel.

Belege: 4.11.0.27: Seite 3,5 s zu spät: PlaybackInfo 0,5 statt 3,5 s, Kapitel danach gespeichert und auch nach einem Serverneustart da. Seite 403: beide Videos laufen, das zweite ohne Abruf der Seite. Pausen von 5 und 10 Minuten nachgemessen. Player 429 und Besucher-Token 403: Verhalten wie vorher. 4.11.0.20 und 4.10.3.0 ebenso (ohne die lange Pausenmessung). Start an einer gemeinsamen Leitung im Nachbau, Seite mit 1.300 KB: Unkomprimiert drückte sie die Messung, bei 6 Mbit/s auf 480p und bei 10 bis 12 Mbit/s auf 720p. Komprimiert (318 KB) sind es 720p und 1080p, so viel wie früher, als der Start auf die Seite wartete. Seite erst ohne, dann mit Kapiteln (alle drei Versionen): in der ersten Minute kein neuer Abruf, danach einer im Hintergrund, beim Öffnen darauf alle Kapitel. Ein Video ohne Kapitel lud die Seite bei 33 Aufrufen in 130 s dreimal.

Verworfen:
- Die Seite weglassen: Kapitel gäbe es nur noch aus Beschreibungen, YouTubes automatische Kapitel fehlten.
- Auf die Seite warten, bis sie da ist: Jeder erste Start zahlt dafür, auch bei Videos ohne Kapitel.
- Die Watch-Seite an die serverweite Pause hängen, nur kürzer: Ein Fehler bei einer Nebensache hielte weiter alle Videos an.
- Eine Seite ohne Kapitel noch im selben Start ein zweites Mal laden: Die meisten Videos haben keine Kapitel, jeder dieser Starts lüde die Seite doppelt.

Mit echtem YouTube (23.12., Elias' Server, Emby 4.11.0.27) hatten 12 von 13 Videos ihre Kapitel sechs Sekunden nach dem ersten Öffnen, sieben davon hatten sie nur von der Watch-Seite. Beim dreizehnten brachte die erste Seite keine, ohne Zeile im Log. Weil auch so eine Seite damals eine Stunde galt, fehlten die Kapitel beim zweiten und dritten Öffnen, nach einem Neustart waren alle fünf da. Die Ursache ist offen: In 50 weiteren Abrufen, 20 davon für dieses Video, war die Liste immer in der Seite. Liefert YouTube einem Server eine Einwilligungsseite, steht bei jedem Video „Watch page for chapters not loaded“ im Log und es bleiben die Kapitel aus der Beschreibung.

## 2026-12-23: Vier Starts dürfen kurz hintereinander kommen (2.1.1.9)

Problem: Zwischen zwei Player-Abrufen lagen immer 5 s. Fünf schnelle Starts warteten im Versuch 0, 4,7, 9,4, 14,1 und 18,8 s. Mindestens vier Zuschauer sollen gleichzeitig schauen können.

Entscheidung: `YouTubeRequestBackoff` hat einen Vorrat von vier Starts. Ist er leer, gilt der Abstand von 5 s wieder, und je 5 s kommt ein Start zurück. Auf Dauer bleibt es beim bisherigen Tempo. Die Grenze von 120 Starts je Stunde und die Pausen nach 403/429 sind unverändert. In DECISIONS.md stand kein Grund gegen einen Vorrat, CODE_GUIDE.md nennt den Abstand eine vorsichtige lokale Grenze.

Belege: 4.11.0.27: Fünf schnelle Starts warten 15, 21, 19, 19 ms und 3,8 s. Vier Zuschauer gleichzeitig mit üblichen Antwortzeiten starten nach 1,5 bis 2,6 s statt 2,9 bis 17,6 s, auf 4.11.0.20 und 4.10.3.0 nach 1,5 bis 2,3 s.

Verworfen:
- Den Abstand verkürzen: Das Dauertempo steigt und damit das Risiko, dass YouTube den Server drosselt.
- Den Abstand je Nutzer führen: YouTube sieht nur die Adresse des Servers.
- Mehr als zwei Auflösungen gleichzeitig: Der dritte und vierte Zuschauer warten dadurch nur rund 0,9 s, dafür stehen nie mehr als zwei Player-Abrufe gleichzeitig offen.

Nicht belegt: Ob YouTube vier Player-Abrufe innerhalb weniger Sekunden von einer Adresse anders bewertet als mit 5 s Abstand.

## 2026-12-23: Fehlt der Sichtbarkeits-Schutz teilweise, bleiben Ordner stehen (2.1.1.9)

Problem: Ließ sich einer der vier Hooks für die Sichtbarkeit nicht setzen, verschwanden auch die öffentlichen Kanäle des Administrators, und die persönlichen Ordner wurden gelöscht. Genau das passierte auf 4.11.0.26 und 4.11.0.27, wo die Hilfsmethode für Abfragen anders aussieht.

Entscheidung:
- Die Hooks werden in umgekehrter Reihenfolge gesetzt. Der Hook auf die Abfrage kommt zuletzt, weil er auf einer neuen Emby-Version zuerst scheitert. Die übrigen verbergen fremde Einträge auch ohne ihn (`YouTubePersonalVisibility.HidesItems`).
- Ist eine der Methoden gegen Patches gesperrt (Emby 4.11.0.24 machte das mit einem Teil des `LibraryManager`), fällt nur ihr Hook weg und nicht alle vier.
- Verbergen die übrigen Hooks noch, bleiben vorhandene persönliche Ordner stehen. Neue kommen erst wieder hinzu, wenn alle Hooks sitzen.
- Verbirgt keiner mehr etwas, werden persönliche Ordner entfernt. Privatsphäre geht hier vor Gesehen-Marken. Das Log sagt, dass persönliche Ordner auf dieser Emby-Version abgeschaltet sind.
- Die Kanäle des Administrators sind für alle gleich und hängen nicht mehr am Schutz.

Belege: 4.11.0.27 mit zwei Testbuilds. Nur der Abfrage-Hook fehlt: 297 Videos, 35 Ordner und alle Marken unverändert, der Administrator sieht die persönlichen Ordner des anderen Nutzers nicht. Alle Hooks fehlen: Die 211 öffentlichen Videos bleiben mit Marken, die 86 persönlichen gehen.

## 2026-12-23: Harmony-Helfer auch bei vollem oder schreibgeschütztem `/tmp` (2.1.1.9)

Ergänzt „Synology DSM 7“ vom 08.12.

Problem: War `/tmp` beim Start von Emby voll oder schreibgeschützt, ließ sich kein einziger Hook setzen. Direkte Wiedergabe, Kapitel, Trailer und Untertitel fielen aus. Weil damit auch der Schutz der persönlichen Ordner fehlte, wurden diese beim nächsten Scan samt Marken entfernt.

Ursache: MonoMod schreibt seinen nativen Helfer beim ersten Patch nach `/tmp`. Der Ausweg über Embys Datenordner griff nur bei `noexec`.

Entscheidung: `HarmonyNativeHelper` schreibt den Helfer vorher zur Probe nach `/tmp` und löscht ihn wieder. Scheitert das, nimmt es denselben Ausweg wie bei `noexec`.

Belege: 4.11.0.27 und 4.10.3.0 mit einem `/tmp` von 4 KB, 4.11.0.27 auch mit schreibgeschütztem: vorher „No space left on device“ und „Read-only file system“ an jedem Hook, nachher sitzen alle. Mit normalem `/tmp` ändert sich nichts.

Verworfen: Den Helfer immer in den Datenordner schreiben. Auf den meisten Servern funktioniert MonoMods eigener Weg, und der Eingriff in dessen private Felder soll die Ausnahme bleiben.

## 2026-12-23: Persönliche Einträge sind auch über ihre Item-ID geschützt (2.1.1.9)

Problem: Ein zweiter angemeldeter Nutzer konnte Titel aus fremden persönlichen Ordnern lesen und die Videos abspielen, wenn er die Item-ID einsetzte. Item-IDs sind fortlaufende Zahlen, sie lassen sich durchprobieren.

Ursache: Die Hooks für Abfragen, Ansichten und DTOs greifen nur, wo Emby Einträge für einen Nutzer auflistet oder beschreibt. `/Items/{Id}/Ancestors`, Download, File, PlaybackInfo, Streams, Wiedergabemeldungen und Sync-Aufträge nehmen die bloße ID und fragen nie nach dem Nutzer.

Entscheidung:
- `YouTubePersonalRequestGuard` legt sich um `AuthenticatedAttribute.AuthService`. Emby ruft diesen Dienst bei jeder Route mit Anmeldung auf, nachdem das Anfrageobjekt gefüllt ist und bevor der Dienst läuft. Der Wächter liest daraus die Item-IDs (`Id` auf Item-Routen, `ItemId`, `MediaSourceId`, `Ids`), löst sie wie Emby auf und antwortet bei verborgenen Einträgen mit 404, wie bei einer ID, die es nicht gibt.
- Die Rollen bleiben, wie sie in diesem Projekt festgelegt sind: Ein Administrator und ein API-Schlüssel ohne Nutzerangabe sehen alles, mit `UserId` nur die Sicht dieses Nutzers.
- Ausgenommen sind Item-Bilder (Emby liefert sie ohne Anmeldung aus, eine Sperre nur für Angemeldete schützt nichts), das Stopp-Signal einer Wiedergabe (sonst bliebe nach einem Entzug das Transkodieren hängen) und Abfragen mit Ergebnisliste (die filtert schon die Datenbank).

Belege: Alle GET-Routen der jeweiligen Emby-Version mit den IDs aus einem fremden privaten Ordner, vorher und nachher. 4.11.0.27: 3730 Aufrufe, 18 Antworten mit privaten Daten, nachher 0. 4.11.0.20: 2127, 8, nachher 0. 4.10.3.0: 3530, 54, nachher 0. 4.11.0.24: 3730, nachher 0. `POST /Sessions/Playing` samt `/Sessions` und `POST /Sync/Jobs` gaben den Titel preis und antworten jetzt mit 404. Besitzer, öffentliche Einträge und der Administrator ohne Nutzerangabe bekommen dieselben Antworten wie vorher. Eine Wiedergabeliste mit einem privaten und einem öffentlichen Video, die der Besitzer für alle öffnet, zeigt anderen nur das öffentliche. Der WebSocket eines zweiten Nutzers bekommt während einer privaten Wiedergabe keinen Titel. Beides auf 4.10.3.0 und 4.11.0.27 geprüft, der WebSocket auch auf 4.11.0.20.

Grenzen: Bilder liefert Emby ohne Anmeldung aus. Der Administrator sieht laufende Wiedergaben mit Titel in der Übersicht und im Aktivitätsprotokoll. Emby selbst schreibt beim Löschen eines Eintrags dessen Titel ins Server-Log.

Verworfen:
- Je Route einen Harmony-Patch: Es sind Dutzende Methoden, ihre Namen sind seit 4.11.0.18 verschleiert, und jede neue Route wäre wieder offen.
- `LibraryManager.GetItemById` filtern: Die Methode kennt keinen Nutzer, und der Kanal-Scan braucht alle Einträge.
- Nur PlaybackInfo prüfen: Streams und Downloads gehen auch ohne vorherige PlaybackInfo.

## 2026-12-23: Sichtbarkeitsprüfung liest nur noch IDs und nur, was die Abfrage berührt (2.1.1.9)

Problem: Jede Bibliotheksabfrage eines Nutzers kostete mit 1.200 persönlichen Ordnern rund 100 ms und mit 4.800 bis 6.000 Ordnern 0,3 bis 1,2 s mehr, auch in anderen Bibliotheken.

Ursache: `GuardQuery` las bei jeder Abfrage alle Ordner des Kanals als volle Objekte und fragte für jeden einzeln nach den Rechten. Jede Frage las die Richtlinie des Nutzers von der Platte und hashte Kanalnamen. Danach baute Emby aus der langen Ausschlussliste einen SQL-Text mit einem Parameter je Ordner, was quadratisch wächst (190 ms bei 6.000).

Entscheidung:
- Entschieden wird an den obersten persönlichen Ordnern direkt unter dem Kanal. Alles darunter hat dieselbe Antwort. Gelesen werden nur IDs, immer über den laufenden `IDataContext`.
- Gleiche Fragen werden je Abfrage einmal beantwortet. Zwischen Abfragen merkt sich der Hook nichts, ein Entzug wirkt sofort.
- Berührt eine Abfrage den Kanal nicht (andere Bibliothek, geöffneter öffentlicher Ordner), prüft der Hook nur diesen einen Ordner. Die Bibliothekswurzel und eine Ansicht wie „Live TV“ grenzen eine Abfrage nicht ein, Emby streicht sie aus der Bedingung oder findet darunter den ganzen Kanal. Dann gilt die Prüfung für alles.
- In die Bedingung kommen die obersten verbotenen Ordner als `ExcludeItemIds` und die Ordner darunter als `ExcludeParentIds`.
- Ab 100 IDs schreibt ein weiterer, entbehrlicher Hook auf `GetParameterizedNotInOrEquals` die Zahlen direkt in den SQL-Text, wie es Embys eigenes `GetInOrEquals` tut.
- Der Rückfall ab 4.11.0.24 (Momentaufnahme) rechnet mit denselben Funktionen, aber je Nutzer im Voraus. Er schließt die verborgenen Ordner bei jeder Abfrage aus, auch in anderen Bibliotheken. Welche Ordner eine Abfrage eingrenzen, müsste er sonst nachschlagen, und an dieser Stelle soll er nichts lesen.

Belege: Median je Abfrage, Besitzer und zweiter Nutzer, vorher und nachher. 4.11.0.27 mit 4.815 Ordnern: ein Item 318 und 581 ms, nachher 5 und 13 ms; Fortsetzen 262 und 757, nachher 4 und 14; Suche 216 und 638, nachher 39 und 43; andere Bibliothek 213 und 567, nachher 3 und 3. 4.10.3.0 mit 4.815 Ordnern: ein Item 315 und 1167, nachher 5 und 10. 4.11.0.20 mit rund 6.000 Ordnern: ein Item 307 und 865, nachher 29 und 33 (102 öffentliche Kanäle, deren Herkunft jede Abfrage prüft). 4.11.0.24: zweiter Nutzer 519, nachher 3. Die Antworten sind gleich: auf 4.11.0.27, 4.10.3.0 und 4.11.0.24 je 306 verglichene Antworten ohne Unterschied, auf 4.11.0.20 558 mit einem Unterschied in der Reihenfolge gleich alter Filme.

Abfrage eines Nutzers auf die Bibliothekswurzel, auf allen drei Versionen: vorher zählte sie 333 statt 238 Einträge und nannte zwei persönliche Ordner anderer mit Namen, nachher antwortet sie wie ohne Ordner. Der Ausschluss in anderen Bibliotheken kostet nichts Messbares: Mit 4.835 Ordnern auf 4.11.0.27 braucht die Filmliste 3,7 ms für den Nutzer, dem 4.800 davon verborgen sind, und 3,6 ms für ihren Besitzer.

Lasttest mit rund 1.600 persönlichen Ordnern und 37.000 Videos, 48 parallelen Schleifen zweier Nutzer, Kanal-Scans, Wiedergabepositionen und einer Profiländerung: 4.11.0.20 vorher 598 Anfragen in 60 Sekunden, die längste 40 Sekunden, nachher 7.051, die längste 1,6 Sekunden. 4.11.0.27 vorher 475 in 45 Sekunden, die längste 19 Sekunden, nachher 4.041, die längste 3,8. 4.10.3.0 vorher 454 in 45 Sekunden, die längste 14 Sekunden, nachher 4.848, die längste 2,0. Auf den beiden letzten Versionen lief nachher ein Testbuild, in dem der Scan die künstlichen Ordner stehen lässt. Neustart mit 16 Schleifen ab der ersten Antwort, je acht Runden auf allen drei Versionen: keine hängende Anfrage.

Verworfen:
- Rechte zwischen Abfragen zwischenspeichern: Ein entzogener Ordner bliebe eine Weile sichtbar.
- Die erlaubten Wurzeln in `AncestorIds` setzen: Das überschreibt die Auswahl der Abfrage und verliert Einträge anderer Bibliotheken.
- Eine eigene Bedingung über `AncestorIds2` in den SQL-Text schreiben: Der Text unterscheidet sich je Emby-Version.
- Embys Freigaben je Nutzer (`UserItemShares`): Das wäre ein Umbau des ganzen Rechtemodells.

## 2026-12-23: Der API-Zwischenspeicher hält für alle persönlichen Konten (2.1.1.9)

Problem: Änderte ein Nutzer seine Kanalliste, las das Plugin die Kanäle aller Nutzer neu von der YouTube-API. Bei 100 öffentlichen und 300 persönlichen Kanälen kostete ein getauschter Kanal 1.504 Abrufe und 380 Sekunden, das Tageskontingent reicht für sechs solche Änderungen.

Ursache: Der Speicher fasste 200 Antworten, ein Scan braucht je Kanal drei bis vier. Persönliche Antworten liegen aus Datenschutzgründen nicht auf der Platte, verdrängte waren also verloren. Außerdem steckte die Profilrevision im Schlüssel, jede Änderung machte alle Antworten dieses Nutzers wertlos.

Entscheidung:
- Die Grenze gilt für den belegten Platz: 64 MB, die Antworten liegen gepackt (Deflate). Eine Seite mit 50 Videos hat etwa 0,5 MB als Text und ein Zehntel davon gepackt, das reicht für rund 700 Kanäle. Die alten 200 Einträge belegten ungepackt geschätzt bis zu 80 MB.
- Der Schlüssel besteht aus Besitzer und Zugangsdaten. Eine laufende Anfrage teilen sich weiterhin nur Aufrufer mit derselben Profilrevision, damit eine geänderte Einstellung sie abbrechen kann.
- Wer unveränderte Werte noch einmal speichert, löst keinen Kanal-Scan aus.

Belege: Derselbe Tausch auf 4.11.0.20 kostet jetzt 5 Abrufe und 4 Sekunden, solange die Antworten der übrigen Kanäle gelten. Auf 4.11.0.27 mit zwei Nutzern zu je 60 Kanälen waren es vorher 616 Abrufe und 156 Sekunden, nachher 5 und 2. Dieselbe Liste erneut gespeichert: 0 Abrufe, kein Scan.

Grenze: Die Antworten gelten 15 Minuten (Videodetails) bis 6 Stunden (Kanaldetails) und liegen bei persönlichen Ordnern nur im Speicher. Die erste Änderung danach oder nach einem Neustart liest wieder alle Kanäle (1.709 Abrufe im selben Aufbau), weil jede Profiländerung einen vollen Kanal-Scan auslöst.

Verworfen:
- Nur die Zahl der Einträge erhöhen: Eine Antwort hat zwischen 1 KB und 0,5 MB, der Speicherbedarf wäre nicht vorhersehbar.
- Persönliche Antworten auf die Platte legen: widerspricht der Entscheidung, private Inhalte nur im Speicher zu halten.

## 2026-12-23: Nur invalid_grant beendet eine Google-Anmeldung, 401 erneuert das Token (2.1.1.9)

Problem: Ein Tippfehler im Client-Secret meldete alle Nutzer bis zum Neustart ab. Ihre Kontoordner leerten sich, die Gesehen-Marken waren weg. Außerdem blieb ein Zugriffstoken, das YouTube mit 401 ablehnte, bis zum Ende seiner Stunde in Gebrauch, in dieser Zeit waren die Kontoordner leer.

Ursache: `invalid_client` und `unauthorized_client` galten wie `invalid_grant` als Ende der Anmeldung. Bei jedem anderen Fehler der Erneuerung meldete das Plugin eine leere Liste, und Emby löscht, was in einer Liste fehlt. Auf 401 folgte keine Erneuerung.

Entscheidung:
- `invalid_grant` beendet die Anmeldung, der Nutzer muss sich neu anmelden. Der Merker gilt für das Paar aus Client-ID und Refresh-Token, weil Google dieselbe Antwort gibt, wenn die Client-ID nicht zum Token passt. Nach der Korrektur fragt das Plugin also wieder.
- Alle anderen Fehler werfen eine Ausnahme. Emby behält dann den Ordnerinhalt bis zum nächsten Abruf. Bei `invalid_client` nennt das Log Client-ID und Secret als Ursache.
- Antwortet YouTube mit 401, erneuert `YouTubeApi.GetJsonAsync` das Token genau einmal und wiederholt die Anfrage. Scheitern mehrere Anfragen am selben Token, erneuert nur die erste.

Belege: 4.11.0.27, Konto mit 8 Ordnern, 48 Videos und 3 gesehenen. Falsches Secret: vorher abgemeldet, 2 Ordner, 0 Videos, Marken nach dem Neustart verloren; nachher durchgehend 8, 48 und 3, nach der Korrektur ohne Neustart weiter. 401: vorher 0 Videos; nachher eine Token-Anfrage und alle Ordner voll. Token-Endpunkt nicht erreichbar: vorher leer, nachher unverändert.

Verworfen:
- Bei 401 mehrfach erneuern: Lehnt YouTube auch das frische Token ab, liegt es am Konto, und jede weitere Anfrage kostet Zeit.
- Zugriffstoken auf der Platte speichern: Sie gelten eine Stunde und lassen sich jederzeit neu holen.

## 2026-12-23: Persönlicher Profilspeicher: „nicht lesbar“ ist ein eigener Zustand (2.1.1.9)

Problem: Ein fehlgeschlagener Schreibvorgang (volle Platte, kurz nicht beschreibbarer Ordner) sperrte die persönlichen Einstellungen aller Nutzer bis zum Neustart. Hatten die Dateien nach einer Wiederherstellung aus einer Sicherung einen anderen Besitzer oder andere Rechte, lehnte das Plugin sie ab, der Katalog hielt das für „keine Profile“, und Emby löschte die persönlichen Ordner samt Gesehen-Marken.

Ursache: `_writeFailed` blieb für immer gesetzt, weil nach einem Fehler beim Umbenennen oder Sichern unklar ist, welcher Stand auf der Platte liegt. Für Lesefehler gab es keinen eigenen Zustand.

Entscheidung:
- Nach jedem Fehler gilt der Stand im Speicher als veraltet. Der nächste Zugriff, der die Dateien in Ordnung findet, liest sie neu und meldet eine Änderung. Damit ist auch der unklare Fall gelöst: Es zählt, was auf der Platte liegt.
- Falsche Rechte und einen falschen Besitzer korrigiert das Plugin über den offenen Dateideskriptor auf 0700 und 0600 und den eigenen Benutzer, wenn der Prozess das darf. Das Log nennt Datei, alten Besitzer und alte Rechte. Verknüpfte Dateien (mehr als ein Hardlink) und Windows-Zugriffslisten korrigiert es nicht.
- Darf der Prozess nicht korrigieren oder ist der Inhalt beschädigt, liefert `YouTubePersonalProfiles.Unavailable` true. Das heißt: Es sind Profile gespeichert, sie sind nicht lesbar. Wo nie etwas gespeichert war, ist der Wert false. Die Eigenschaft sieht jedes Mal nach und öffnet einen beim Start unlesbaren Speicher nachträglich, ohne Neustart.

Belege: 4.11.0.27, zwei Nutzer mit privaten Ordnern (113 und 59 Videos, 6 und 2 gesehen). Ordner 0755, Dateien 0644, Besitzer 1234, Neustart: vorher 55 Videos und 0 gesehen bei beiden, Einstellungsseite 503 auch nach der Korrektur von Hand; nachher korrigiert und geloggt, alles unverändert. Schreibfehler (Ordner unveränderlich gesetzt): vorher 503 bis zum Neustart, nachher speichert der zweite Versuch.

Verworfen:
- Rechte gar nicht mehr prüfen: Die Dateien enthalten API-Schlüssel und Google-Token.
- Nach einem Schreibfehler den Stand im Speicher weiter ausliefern: Er kann älter sein als die Datei, der nächste Schreibvorgang würde die neuere überschreiben.

## 2026-12-23: Startseite lädt trotz einer Zeile zu einem verborgenen Ordner (2.1.1.9)

Problem: Zeigt eine Zeile der Startseite auf einen Ordner, den der Nutzer nicht sehen darf, antwortet `GET /Users/{Id}/HomeSections` mit 404. Die Startseite bleibt leer, auch der Dialog zum Bearbeiten, die Zeile lässt sich also nicht entfernen. Das passiert zum Beispiel nach dem Wechsel von „Shared“ auf „OwnUser“.

Ursache: Emby beschreibt die Ordner aller Zeilen in einer Antwort. Der DTO-Hook lehnt den verborgenen mit 404 ab und bricht damit die ganze Antwort ab.

Entscheidung: Ein entbehrlicher Hook auf die Methode, die die gespeicherten Zeilen mit ihren Ordnern zusammenstellt (gesucht nach Signatur, in 4.10.3.0, 4.11.0.20 und 4.11.0.27 gibt es genau eine), nimmt die Zeile heraus. Beim Bearbeiten bleibt sie ohne Ordner stehen, wie die Zeile eines gelöschten Ordners, damit der Nutzer sie löschen kann.

Belege: 4.10.3.0, 4.11.0.20 und 4.11.0.27, zweiter Nutzer mit drei Zusatzzeilen, davon zwei auf einen fremden privaten Ordner. Vorher 404, nachher alle übrigen Zeilen, im Bearbeiten-Modus alle drei, zwei davon ohne Ordner. Der Besitzer sieht seine drei Zeilen vorher und nachher.

Verworfen:
- Den DTO-Hook null statt 404 liefern lassen: Andere Routen verlassen sich auf den Fehler, sonst käme dort eine leere Beschreibung an.
- Zeilen beim Wechsel der Sichtbarkeit aus den Nutzereinstellungen löschen: Beim Zurückschalten wären sie verloren.

## 2026-12-23: Profil und Google-Token gehen mit dem gelöschten Nutzer (2.1.1.9)

Problem: Löschte ein Administrator einen Emby-Nutzer, blieben Kanalliste, API-Schlüssel und Google-Anmeldung verschlüsselt gespeichert.

Entscheidung:
- Beim Ereignis `UserDeleted` entfernt das Plugin das Profil und widerruft das Token bei Google. Eine gerade laufende Anmeldung des Nutzers endet dabei auch, sonst legte ihr Abschluss das Profil neu an. Die Arbeit läuft in einem eigenen Task, weil Emby das Ereignis innerhalb seiner Sperre auf die Nutzerliste auslöst.
- Ein Widerruf beendet bei Google den Zugriff auf das ganze Konto. Ist ein anderer Nutzer dieses Servers mit demselben Konto angemeldet, entfällt er. Das gilt jetzt auch für das normale Abmelden.
- Beim Start entfernt das Plugin Profile ohne Nutzer, dabei ohne Widerruf: In einer kopierten Installation benutzt das Original die Token noch.
- Emby legt bei leerer Nutzerdatenbank einen neuen ersten Nutzer an. Die Liste gilt deshalb nur, wenn sie einen der Profilbesitzer kennt oder ein Nutzer älter ist als der Profilspeicher. Sonst bleiben die Profile liegen, und das Log sagt es.

Belege: Nutzer gelöscht auf 4.11.0.27, 4.11.0.20 und 4.10.3.0: Profil und Token sind weg, vorher (4.11.0.27) blieben sie liegen. Auf 4.11.0.27 außerdem: ein Widerruf, bei gleichem Google-Konto eines anderen Nutzers keiner. Waise beim Start entfernt, 0 Widerrufe. Mit weggenommener `users.db` blieben beide Profile liegen, nach dem Zurücklegen lief alles weiter.

Verworfen:
- Verwaiste Profile nach einer Frist löschen: Die Frist sagt nichts darüber, ob die Nutzerliste stimmt.

## 2026-12-23: Keine privaten Titel und Kanal-IDs im Log (2.1.1.9)

Problem: Die Sortiernamen-Reparatur schrieb je Video den neuen Sortiernamen ins Log, der mit dem Titel endet, auch in persönlichen Ordnern. Der Upload-Wächter nannte die Kanal-ID, auch wenn nur ein persönlicher Ordner den Kanal zeigt.

Entscheidung: Die Reparatur nennt nur noch die Item-ID. Der Wächter nennt bei Kanälen, die ausschließlich in persönlichen Ordnern stehen, die Item-IDs der Ordner, bei öffentlichen weiter die Kanal-ID. Mit der Item-ID kann ein Administrator den Eintrag finden.

Belege: Neue Videos auf einem öffentlichen und auf privaten Kanälen. Vorher (4.10.3.0) stehen die privaten Titel und Kanal-IDs im Log. Nachher (4.11.0.27) nennt es „2 new video(s) on personal folder 820, 844“ und beim öffentlichen Kanal weiter die Kanal-ID, keine Zeile des Plugins enthält einen privaten Titel.

Verworfen:
- Titel nur bei persönlichen Einträgen weglassen: Der Titel hilft bei der Fehlersuche nicht mehr als die ID, und eine Unterscheidung lässt sich bei der nächsten Änderung übersehen.

## 2026-12-23: Bild und Ton bleiben bei 60 Bildern je Sekunde zusammen, 50 werden zu 25 (2.1.1.9)

Ergänzt „Bildrate: bleibt bei 30 fps“ vom 16.12. Die Grenze von 30 gilt weiter.

Problem: Bei jedem Video mit 60 Bildern je Sekunde lag das Bild 67 ms hinter dem Ton. Gemessen mit einem Testvideo, dessen Blitz und Piepton zur selben Zeit kommen, auf 4.11.0.27, 4.11.0.20 und 4.10.3.0. Videos mit 30 Bildern lagen unter 1 ms.

Ursache: Die Ausgabe ist auf 30 Bilder begrenzt (`-r:v:0 30`). ffmpeg lässt dabei ein Bild erst weg, wenn es mehr als ein Ausgabebild zu spät ist. Bis dahin reiht es die überzähligen Bilder ein, und der Rückstand aus den ersten Bildern bleibt bis zum Ende.

Entscheidung:
- Vor dem fertigen Befehl steht bei eigenen Quellen mit fester Ausgaberate `-frame_drop_threshold 0.1` (`YouTubeAdaptiveOutput.InSync`). Damit fällt ein Bild sofort weg, wenn seine Zeit vorbei ist. Die Option ist global und gilt für alle Ausgaben des Befehls. Elias' Leiter übernimmt den Teil bis zum letzten `-i` unverändert, also gilt sie dort für alle Stufen.
- 48, 50 und 60 Bilder werden halbiert, jede andere Rate über 30 wird auf 30 begrenzt (`YouTubeDirectQualityPolicy.OutputFrameRate`). Aus 50 wurden vorher 30: Von fünf Bildern blieben drei, die Bewegung lief ungleichmäßig. YouTubes Stufen bis 480p haben bei solchen Videos ohnehin die halbe Rate.

Belege: Auf allen drei Versionen höchstens 1 ms Versatz, ab 0 und 5:00, über einen Wechsel 1080p60, 480p30 und zurück, und im HTTPS-Weg. Aus 50 Bildern werden 25 ohne Zeitsprung, auch beim Wechsel auf eine Stufe mit 25 und bei einem Client, der höchstens 30 erlaubt. Videos mit 30 Bildern haben gleich viele Bilder wie vorher. ffmpeg 5.1 (4.10.3) und 8.0 (4.11) kennen die Option. Auf einer GPU nicht gemessen; die Auswahl der Bilder sitzt in ffmpeg vor jedem Encoder an derselben Stelle.

Mit echtem YouTube (23.12., Elias' Server, 4.11.0.27 ohne GPU) kommt der Ton rund ein Quellbild nach dem Bild: 16 bis 17 ms bei 60 und 35 bis 39 ms bei 30 Bildern je Sekunde, von Anfang an und nach einem Sprung gleich. Vermutlich schiebt Embys `-start_at_zero` Bild- und Ton-Eingang jeden für sich auf null. Das bleibt so.

Verworfen:
- `fps=30` als erster Filter: im Versuch gleich genau. Es ändert aber die Form von Embys Filterkette, die das Plugin und Elias' Leiter prüfen, und ffmpeg baut die Kette bei jedem Größenwechsel neu.
- Den Ton verschieben: Der Versatz hängt davon ab, mit welcher Bildrate die Wiedergabe beginnt und wohin die Qualität wechselt.
- 60 Bilder ausgeben: doppelte Last für den Encoder.

## 2026-12-23: Qualität nach Bildfläche statt nach Höhe, Leiter folgt Embys Ausgabegröße (2.1.1.9)

Problem: Ein Short lief höchstens in 480x854 und hieß „854p“. Grenze und Leiter verglichen die Höhe, und die nächste Stufe eines Hochkant-Videos hat 1280 Zeilen. Umgekehrt lud der Software-Weg immer die beste Stufe, auch wenn der Client 480p verlangte: Der Reviewer fand 1080p-Segmente für eine 852x480-Ausgabe.

Entscheidung:
- `YouTubeDirectQualityPolicy.Quality` rechnet Breite und Höhe in YouTubes „p“ um: die kurze Seite, mindestens aber die lange Seite mal 9/16. 1080x1920 und 1920x804 sind damit 1080p. Grenze, Leiter, Startbudget, Name und Log benutzen diesen Wert.
- Steht in Embys Filterkette schon eine Zielgröße, nimmt `YouTubeAdaptiveOutput` sie für die eigene Skalierung, und die Leiter endet bei der günstigsten Stufe, die diese Größe füllt. Vorher galt das nur beim GPU-Entpacken, und dort endete sie bei der nächstkleineren.
- Eine Stufe, die mehr kostet als eine bessere, fliegt aus der Leiter. War es die Stufe, mit der die Startmessung beginnen wollte, beginnt die Wiedergabe mit der besten, die nicht mehr kostet. Ohne diesen Ersatz lief das Video ohne jede Anpassung.
- Der Ton kommt aus der Gruppe der besten Stufe. Bei schwacher Startmessung blieb sonst die 48-kbit/s-Spur bis zum Ende, auch wenn das Bild auf 1080p stieg. Der Schlüssel einer Tonspur enthält die Gruppe nicht mehr, damit eine gemerkte Auswahl beim nächsten Start noch passt.

Außerdem:
- Ein Nutzer ohne das Recht „Videos konvertieren“ bekommt von PlaybackInfo jetzt `NotAllowed`. Emby gab ihm eine Adresse, deren erstes Segment mit HTTP 500 endete, weil Bild und Ton getrennte Eingänge sind und immer umgerechnet wird.
- Ein fremder Ordner im Manifest-Zwischenspeicher (Synology legt `@eaDir` an) beendet nicht mehr jede Wiedergabe.
- Lässt sich eine PlaybackInfo-Methode nicht patchen, bleiben Kapitel, Trailer und Untertitel trotzdem an. Mehr als zwei passende Codec-Methoden in einer künftigen Emby-Version schalten die direkte Wiedergabe nicht mehr ab, der Hook darauf ändert mehrfach aufgerufen nichts.

Belege (Nachbau, Emby 4.11.0.27): Short 1080x1920 wird gemeldet und für einen Web-Client mit 1080 Zeilen als 608x1080 aus der 720p-Stufe geliefert. Client mit 480p lädt nach dem ersten Segment nur noch 480p. Bei einer Leitung, die von 20 auf 2,2 und 1,1 Mbit/s fällt, geht es auf 360p und kurz auf 240p, mit 2.1.1.7 bis auf 144p für 23 Segmente.

Verworfen: Immer die beste Stufe laden und verkleinern. Das Bild ist etwas schärfer, kostet aber ein Mehrfaches an Leitung und Entpackzeit, und der GPU-Weg macht es seit 2.1.1.0 schon anders.

## 2026-12-23: Mehrsprachige Videos starten mit dem Originalton (2.1.1.9)

Problem: Ein englisches Video mit 22 Tonspuren startete auf Arabisch, ein anderes mit 8 Spuren auf Deutsch. Betroffen war jeder Nutzer, der in Emby die Standardspur abspielen lässt.

Ursache: Im HLS-Master steht bei allen Spuren `DEFAULT=NO`, auch beim Original. Das Original heißt dort „English - original“, erkannt wurden nur „Original“ und „(Original)“. Danach entschied das Alphabet der Sprachkürzel. Der HTTPS-Weg wählte richtig, weil dort `audioIsDefault` nur am Original steht.

Entscheidung:
- Original ist die Spur, deren Name mit dem Wort „original“ endet („English - original“, „English original“, „English (Original)“) oder deren Kennung `YT-EXT-AUDIO-CONTENT-ID` auf `.4` endet. Dieselbe Kennung steht in der Player-Antwort (`en.4`), synchronisierte Spuren enden dort auf `.3` und `.10`.
- In Emby heißen die Spuren wie im HTTPS-Weg „English (Original)“ und „Deutsch (automatisch synchronisiert)“ statt „Deutsch - dubbed-auto“. Der Schlüssel einer Spur bleibt YouTubes Name, damit eine gemerkte Auswahl weiter passt.

Belege: Master und Player-Antwort zweier echter Videos vom 23.12. Im Nachbau mit denselben Angaben startete 2.1.1.7 mit der deutschen Spur, jetzt spielt auf allen drei Versionen die englische (am Ton gemessen). Die deutsche Spur läuft, wenn man sie wählt, und wer in Emby Deutsch bevorzugt und die Standardspur abgeschaltet hat, bekommt sie von selbst. Emby merkt sich die Spur je Video. Eine unter 2.1.1.7 gemerkte falsche Spur gilt nicht mehr, weil sich die Schlüssel der Spuren in 2.1.1.9 geändert haben.

Verworfen:
- Die Reihenfolge im Master nehmen: Das Original stand in beiden Videos zuletzt, zugesichert ist das nirgends.
- Die Sprache aus der Data API nehmen (`defaultAudioLanguage`): Sie fehlt bei vielen Videos.

## 2026-12-23: Transport laufender Wiedergaben: ffmpeg bremst YouTube nicht mehr, Adressen werden erneuert, jeder Zuschauer regelt für sich (2.1.1.9)

Löst aus dem Eintrag vom 20.12. (2.1.1.6) zwei Punkte ab: die verworfene Idee, bei verweigerten Segmenten neue Adressen zu holen, und die hingenommene Sperre aller Stufen nach einem Netzausfall. Ergänzt die Einträge vom 16.12. (2.1.1.4, ruhigeres Umschalten) und vom 29.11. (2.1.0.4, Segmente über den Loopback-Server).

Problem, aus Elias' Live-Log vom 08. bis 22.12.: 166 Segmente scheiterten endgültig, jedes ist ein Sprung im Bild, den der Ton nicht mitmacht. 73 davon sind „timed out“, obwohl YouTube lieferte. Von 325 Schritten nach unten waren rund 120 unnötig, ffmpeg war dabei zwei Minuten voraus.

Ursachen, jede im Nachbau gezeigt:
- Emby hält ffmpeg an, wenn genug vorgerechnet ist. Der Proxy schrieb direkt an ffmpeg und wartete mit. Die Zehn-Sekunden-Frist lief dabei weiter und brach das Segment ab, oder YouTube schloss die Verbindung.
- ffmpeg öffnet das nächste Segment schon beim Lesen des aktuellen, für Bild und Ton. Mit 8 Plätzen und 4 Verbindungen je Host wartete der dritte Zuschauer eines 1080p60-Videos bis zu eine Minute.
- YouTubes Adressen gelten etwa sechs Stunden und nur für die öffentliche IP, unter der sie geholt wurden. Nach der nächtlichen Zwangstrennung kam für alle Segmente 403, die Wiedergabe war zu Ende.
- Drei Versuche in zwei Sekunden überbrücken keine getrennte Leitung.
- Alle Zuschauer eines Videos teilten sich eine Schätzung und eine Stufe. Der langsamste zog die anderen mit.
- Der Weg über einzelne Dateien (Videos mit DRM-Master) hatte einen einzigen Versuch je Stück. Ein 503 beendete die Wiedergabe mit HTTP 500.
- Jede Segmentadresse lag als eigenes `Uri`-Objekt im Speicher. Ein Zehn-Stunden-Video kostete 290 MB je Start.

Entscheidung:
- Zwischen YouTube und ffmpeg liegt ein Puffer im Speicher (`YouTubeSegmentReadAhead`, 32 MB je Segment, 256 MB insgesamt). Die ersten Bytes gehen weiter sofort an ffmpeg. Fristen laufen nur, während auf YouTube gewartet wird.
- 32 Plätze und 32 Verbindungen je Host für Medien. Warten auf einen Platz zählt nicht als langsame Leitung.
- Scheitert ein Segment, geht es mit Pausen von 0,4 bis 5 s weiter: bis 75 s, wenn YouTube mit einem Fehler antwortet, bis 5 min, wenn nichts antwortet. Emby ist meist ein bis zwei Minuten voraus, Warten kostet dann nichts.
- Lehnt YouTube mit 403, 404 oder 410 ab, kommt das Segment wie bisher zuerst aus einer anderen Stufe. Lehnen alle ab oder ist die Adresse über ihr Ende hinaus, fragt `YouTubeHlsRenewal` den Player einmal neu und ersetzt alle Listen des Videos. Höchstens eine Anfrage in 5 min je Start, nach einem Fehlschlag frühestens nach 15 s. Data-API-Quota kostet das keine.
- Nach einer langen Pause sind Liste und Adressen alt. Auch das neue Laden der Liste wird bis zu 75 s wiederholt, ein sofortiger Fehler ließe ffmpeg Segment um Segment überspringen. Fehlt die Stufe unter den neuen Adressen, kommt das Segment aus einer anderen.
- Gesperrt wird eine Stufe nur noch bei klarer Ablehnung, oder wenn sie dreimal scheiterte und die nächste sofort lieferte. Ein Netzausfall sperrt nichts mehr.
- Jeder ffmpeg-Lauf bekommt eine eigene Nummer in den Segmentadressen und damit einen eigenen Zustand (`Reader`): Stufe, Schätzung, Vorsprung. Beim Spulen startet der neue Lauf mit dem letzten Stand.
- Der Proxy schätzt, wie viele Sekunden ffmpeg voraus ist. Bleiben nach einem langsamen Segment mindestens 20 s, geht es nur herunter, wenn die Schätzung die Stufe nicht mehr trägt (85 % statt 60 % Reserve) oder zwei Segmente hintereinander länger als ihre Spieldauer brauchten. Ohne Vorsprung gelten die Regeln vom 16.12.
- Gemessen wird über alle laufenden Übertragungen eines Laufs, weil zwei parallele Segmente je nur einen Teil der Leitung sehen.
- Der Dateiweg wiederholt jedes Stück genauso, beginnt mit 512 KB (ffmpeg wartet auf das erste Stück) und darf nach 10 min wieder neue Adressen holen.
- Adressen werden ohne den gemeinsamen Anfang gespeichert. Listen verfallen 30 min nach dem letzten Zugriff und werden bei Bedarf neu gelesen, der Zugang selbst bleibt 12 h nach dem letzten Zugriff (vorher 6 h nach dem Start).

Belege (Nachbau von YouTube, Emby 4.11.0.27, vorher 2.1.1.7 mit dem WHERE-Fix, nachher dieser Stand):
- ffmpeg hält 11 bis 14 s mitten im Segment an: vorher 1,5 von 3,9 MB, nachher vollständig mit einer Anfrage je Segment.
- Leitung 45 s weg: vorher 9 Bild- und 9 Ton-Segmente verloren, nachher keines.
- Neue öffentliche IP oder abgelaufene Adressen: vorher alle weiteren Segmente 403, nachher ein Player-Aufruf und keine Lücke.
- Fünf Zuschauer eines 1080p60-Videos an 60 Mbit/s: vorher fällt jeder für drei Segmente auf 720p, nachher bleiben alle auf 1080p60.
- Dateiweg: 40 s Ausfall und fünfmal 503 vorher HTTP 500, nachher ohne Lücke; zwei hängende Antworten vorher 2,2 s Sprung, nachher keiner.
- Zehn-Stunden-Video: 15 bis 20 statt 290 MB je Start.
- Weiterschauen nach 31 min Pause, Adressen abgelaufen, der Player antwortet erst beim zweiten Mal, mit Embys ffmpeg aus 4.11.0.27: Ohne die Wiederholung fehlten 375 Segmente, gut 31 min Video. Mit ihr fehlt keines, auf 4.10.3.0 ebenso.
Die lange Pause ist nur im Nachbau geprüft, das Übrige am 23.12. auch mit echtem YouTube in einem Wegwerf-Emby auf Elias' Server.

Verworfen:
- Jedes Segment erst ganz laden und dann ausliefern: Das war schon am 29.11. zu langsam für Embys 15 s bis zur ersten Ausgabe.
- Die Frist nur verlängern: YouTube schließt eine Verbindung, von der lange niemand liest, und der Platz bleibt belegt.
- Adressen nach der Uhr erneuern: Das kostet Player-Aufrufe für jede Wiedergabe, auch wenn nie etwas abläuft, und hilft bei einer neuen IP nicht.
- Unbegrenzt wiederholen: Ein gelöschtes oder gesperrtes Video hielte ffmpeg und einen Platz fest.

## 2026-12-23: Sichtbarkeits-Hook bindet auch die WHERE-Methode von Emby 4.11.0.26 und 4.11.0.27 (2.1.1.9)

Problem: Auf der Beta 4.11.0.27 fehlen mit 2.1.1.7 alle Kanalordner, beim Admin und bei jedem Nutzer. Übrig bleiben nur Playlist-Ordner. Im Log steht „Personal catalog visibility unavailable; new personal folders are disabled“.

Ursache: Emby 4.11.0.26 hat an die interne Methode, die die WHERE-Bedingungen einer Abfrage baut, zwei optionale Schalter angehängt, 4.11.0.27 zwei weitere. Das Plugin suchte die Methode über die exakte Parameterliste und fand sie nicht mehr. Damit fielen alle vier Sichtbarkeits-Hooks aus.

Entscheidung: Fest sind nur noch die vier führenden Parameter. Dahinter dürfen beliebig viele `bool` oder `bool?` stehen, und es muss genau eine Methode passen. Die Strukturprüfungen in `FindTargets` (welche Methode ruft wen in welcher Reihenfolge auf) bleiben unverändert, sie sind weiter der eigentliche Beweis.

Belege: `FindTargets` liefert mit dem Fix auf 4.10.3.0, 4.11.0.20, .24, .26 und .27 je vier Bindungen, ohne den Fix auf .26 und .27 keine. Im Wegwerf-Emby 4.11.0.27 sehen Admin und Nutzer die Kanalordner wieder.

Verworfen:
- Eine Liste bekannter Parameterformen: Die nächste Beta mit einem weiteren Schalter bricht wieder.
- Die Methode nur über ihren Namen suchen: Ab 4.11.0.18 sind private Namen verschleiert.

## 2026-12-23: Upload-Wächter pausiert, solange der Feed-Server 503 antwortet (2.1.1.8)

Problem: Seit 2.1.1.7 ist belegt, warum die RSS-Feeds morgens scheitern: Am 23.12. antwortete der „YouTube RSS Feeds server“ von 04:00 bis 07:24 UTC auf jeden gescheiterten Abruf mit HTTP 503, achtmal für alle 15 Feeds zugleich, dazwischen für einen Teil. Der Wächter fragte trotzdem jede Minute alle Feeds ab. Elias vermutet, dass YouTube genau deshalb weiter sperrt, und will seltener abfragen.

Entscheidung: Drei 5xx-Antworten hintereinander beenden die Runde. Danach pausiert der Wächter 5 Minuten, bei jeder weiteren solchen Runde doppelt so lange, höchstens 30 Minuten. Die erste Runde, die wieder einen Feed liest, setzt die Pause zurück. Eine Logzeile nennt Pause und Gründe, eine zweite das Ende. Einzelne 503 zwischen erfolgreichen Abrufen lösen nichts aus.

Folge: Ein Video aus dem Ausfallfenster erscheint höchstens bis zu 30 Minuten später als bisher; der Kanalscan bleibt der Rückfall.

Verworfen:
- Feste 30 Minuten wie bei 429: verschenkt bei kurzen Aussetzern unnötig Zeit; 503 kommt hier in Blöcken mit Lücken.
- Nur den betroffenen Feed pausieren: die 503 treffen alle Feeds zugleich, der Server ist als Ganzes überlastet oder sperrt die IP.
- Morgens fest pausieren: das Fenster stammt von einem Server und kann sich verschieben, andere Installationen haben andere Zeiten.

## 2026-12-22: Upload-Wächter schreibt den Grund gescheiterter Feeds ins Log (2.1.1.7)

Problem: Auf Elias' Server scheitern an 7 Tagen seit dem 12.12. morgens zwischen etwa 06 und 09 Uhr Berliner Zeit alle RSS-Feeds („15 feeds, 0 read, 15 failed“), in mehreren Blöcken. Ein Abruf aus dem Emby-Container zu anderer Zeit liefert 200 in 0,5 s, der Container hat nur IPv4, nächtliche Dienste am Host waren unauffällig, eine 429-Zeile fehlt. Den Grund konnte niemand belegen, weil der Wächter HTTP-Fehler, leere Feeds, Umleitungen und Netzfehler gleich als „failed“ zählt und nichts davon loggt. Außerdem schrieb er die Sammelzeile bei Totalausfall jede Minute und bei Teilausfall nie.

Entscheidung: `ReadFeedAsync` liefert einen Grund mit („HTTP 404“, „redirected to <host>“ für eine Consent-Seite, „no feed“ für anderes HTML, „empty feed“, „timeout“, Socket-Fehlercode oder Ausnahmetyp). Die Sammelzeile nennt die Gründe gezählt und erscheint, wenn sich der Zustand ändert (alle gelesen, einige gescheitert, alle gescheitert), bei Totalausfall höchstens alle 15 Minuten. Am Verhalten ändert sich nichts.

Verworfen:
- Jeden gescheiterten Feed einzeln loggen: bei 15 Feeds und drei Stunden Ausfall rund 2.700 Zeilen.
- Erst länger am Server mitschneiden (tcpdump, curl im Minutentakt): misst den Weg des Plugins nicht (eigener HttpClient, Umleitungen, Header) und braucht eine Sitzung im Zeitfenster.

## 2026-12-20: Verweigertes Segment kommt aus einer anderen Stufe (2.1.1.6)

Problem: Elias' Fire-TV-Wiedergabe „SKROLL“ (20.12., 2.1.1.4, Emby 4.11.0.20) blieb bei 23:22 stehen. Das Plugin war wegen knapper Leitung auf 360p gegangen, danach lehnte YouTube 52 Video-Segmente dieser Stufe in Folge ab (je Versuch nach 0,3 bis 0,5 s, also schnelle Ablehnung, kein Timeout). Der Proxy versuchte jedes Segment dreimal mit derselben URL und antwortete dann mit 502. ffmpeg übersprang die Segmente, es entstand eine Lücke von etwa 4 Minuten mit stehendem Bild.

Ursache: Ein gescheitertes Segment hatte keine Folgen für die Stufenwahl. `Observe` läuft nur nach erfolgreichen Segmenten, die Gruppe blieb auf der verweigernden Stufe, und jedes Folgesegment scheiterte genauso. Den Grund der Ablehnung zeigte das Log nicht, weil `YouTubeDirectHttp.StreamSegmentAsync` jede eigene Fehlermeldung (auch den HTTP-Status) durch einen festen Text ersetzte. Warum YouTube die 360p-Segmente ablehnte, ist deshalb nicht belegt.

Entscheidung:
- Scheitert ein Segment, bevor ein Byte an ffmpeg ging, sperrt der Proxy diese Stufe für 2 Minuten und liefert dasselbe Segment aus der nächsten nicht gesperrten Stufe (bei Gleichstand die niedrigere). Höchstens zwei andere Stufen, je ein Versuch ohne Wiederholung, damit ffmpeg im schlimmsten Fall nur kurz wartet. Die Varianten sind segmentgleich (geprüft über `Validated`), daher passt das Segment nahtlos.
- Gesperrt wird nur die Stufe, die alle ihre Versuche verloren hat oder die YouTube eindeutig abgelehnt hat (403/404/410). Ein einzelner anders gescheiterter Ausweichversuch sperrt nicht, weil ein Verbindungsabbruch oder volle Abrufplätze eine gesunde Stufe sonst 2 Minuten kosten würden.
- Antwortet YouTube eindeutig mit 403, 404 oder 410, wiederholt der Proxy dieselbe URL nicht, sondern weicht sofort aus. Grund: Diese Antworten kommen beim zweiten Versuch genauso, und ffmpeg soll nicht unnötig warten. Andere Fehler (TLS, Abbruch, Timeout) behalten ihre drei Versuche, für die gab es die Wiederholung ursprünglich.
- Die Gruppe wechselt mit auf die neue Stufe. `Observe` überspringt gesperrte Stufen beim Schritt nach unten und geht nicht auf eine gesperrte Stufe hoch.
- Kein Ausweichen beim ersten Segment nach einem Playlist-Abruf (`FreshReader`, ffmpeg 5.1 stürzte bei fremdem Erstsegment ab), vor der Ausrichtungsprüfung, bei abgeschaltetem oder festgehaltenem Wechsel. Dort gilt weiter nur die Startstufe.
- Unbekannte Segmentnummer (404), ein abgebrochener ffmpeg-Leser und Abbruch sperren keine Stufe, weil sie nichts über die Stufe sagen.
- Das Log nennt den Grund: HTTP-Status beziehungsweise Ausnahmetyp (bei Socket-Fehlern der Fehlercode), nie die URL.
- Fällt kurz das ganze Netz aus, sind nach wenigen Segmenten alle Stufen gesperrt. Dann kommt 2 Minuten lang alles aus der Startstufe, ohne Wechsel nach oben. Das nehmen wir hin: Ohne Netz hilft keine Stufe, und danach läuft die Startstufe, die die Startmessung getragen hat.

Verworfen:
- Bei verweigerten Segmenten die Playlist der Stufe neu holen (frische signierte URLs): Ob die Ablehnung an alten URLs lag, ist nicht belegt (der Alterungstest wurde nicht zu Ende geführt), und ein Playlist-Abruf kostet mehr Zeit als das Segment aus der Nachbarstufe.
- Mehr Wiederholungen derselben URL: Die 52 Segmente scheiterten alle dreimal, mehr Versuche verlängern nur das Warten.
- Bei Fehlern auf die Startstufe zurückfallen statt auf die Nachbarstufe: Die Startstufe kann selbst die verweigernde sein, und der Sprung wäre oft größer als nötig.
- Eine verweigernde Stufe für die ganze Wiedergabe sperren: Eine kurze Störung würde dann dauerhaft Qualität kosten. 2 Minuten reichen, um die Lücke zu überbrücken.

## 2026-12-20: Upload-Wächter verwirft bekannte Shorts statt sie nachzufüllen (2.1.1.5)

Problem: Bei ausgeschalteten Shorts schrieb der Upload-Wächter auf Elias' Server alle paar Minuten „1 new video(s) on …, 1 folder(s) refilled, 0 now in the library“ (Befund 16.12.). Ein neuer Short steht im RSS-Feed, kommt aber durch den Shorts-Filter nie in einen Ordner. Der Wächter hielt ihn deshalb für „Feed schneller als Uploads-Playlist“ und füllte bis zu sechsmal nach, jedes Mal 1 bis 2 Quota-Einheiten und eine Logzeile.

Entscheidung: Vor dem Füllen prüft der Wächter bei ausgeschalteten Shorts jede neue ID über `IsShortByUrlProbeAsync` (dieselbe `/shorts/<id>`-Prüfung, mit der das Plugin Shorts beim Füllen erkennt; keine Quota, einen Tag gecacht). Shorts fliegen aus der Warteliste, sind es alle, entfällt die Füllung. Nach einer Füllung gilt dasselbe bei eingeschalteten Shorts, wenn der Kanal einen Videos-, aber keinen Shorts-Ordner hat: Der Videos-Ordner filtert Shorts heraus, erneutes Füllen bringt den Short also nie. In allen anderen Ordnern (Uploads-Playlist, Shorts-Ordner) kann ein Short wie jedes Video nur später in der Uploads-Liste stehen und behält seine Füllversuche. Eine unklare Antwort (Drosselung, Consent-Seite, Netzfehler) lässt die ID wie bisher ausstehend, damit nie ein normales Video verloren geht.

Verworfen:
- Beim Filtern in den Ordnern (`ApplyFolderFilters`, `Folders.cs`, `Aggregates.cs`) die entfernten Shorts in einer gemeinsamen Liste merken: vier Filterstellen mit eigener Logik, leicht zu übersehen, und der Wächter müsste trotzdem erst füllen, bevor er es weiß.
- Shorts im Feed am Titel oder an `#shorts` erkennen: unzuverlässig, viele Shorts tragen keinen Hinweis.
- Die Höchstzahl der Füllversuche senken: träfe auch echte Videos, die die Uploads-Playlist erst später zeigt.

## 2026-12-16: Ruhigeres Umschalten im Plugin (2.1.1.4)

Problem: In Elias' Fire-TV-Wiedergabe vom 16.12. (17:07 UTC) schaltete das Plugin oft hin und her, zum Beispiel 1080p → 720p → 1080p → 1440p innerhalb weniger Sekunden. Die geglättete Schätzung lag dabei bei 30 bis 260 Mbit/s. Auslöser war die Regel „sofort runter, wenn ein Segment mehr als 80 % seiner Spieldauer braucht“: Ein einzelner CDN-Hänger, oft beim ersten Byte, kostete schon eine Stufe.

Belege: Im Nachbau bremst ein Quellenwechsel ffmpeg nicht, gemischte Quellen liefen nie unter 1,7x. Ein Wechsel ist aber ein neuer Decoder-Aufbau und für den Zuschauer ein Schärfesprung.

Entscheidung:
- Sofort runter nur noch in drei Fällen: wenn ein Segment länger als seine Spieldauer brauchte, wenn zwei Segmente hintereinander langsam waren (über 60 % und dann über 80 %), oder wenn die Schätzung die Stufe nicht mehr trägt.
- Nach einem Schritt nach unten 4 Segmente lang kein Schritt nach oben.

Verworfen: Die Schwelle nur von 80 % auf 100 % anheben. Dann würden zwei knapp langsame Segmente hintereinander nicht mehr erkannt, und der Puffer liefe leer.

## 2026-12-16: Ab Werk höchstens 1080p, 4K nur auf Wunsch (2.1.1.3)

Löst die automatische Anhebung einer gespeicherten 1080 auf 2160 ab, siehe Eintrag vom 15.12.

Problem: Elias' 4K-Test am Fire TV (16.12. 17:07 UTC, 2.1.1.2) blieb sichtbar bei niedrigster Qualität und ruckelte.
- Emby gab 31,5 Mbit/s vor. Das Plugin setzte deshalb 2160p als Ziel. Die GPU entpackte, und die eigene Kette griff.
- Mit dem 4K-Ziel und der fünfstufigen Server-Leiter lief ffmpeg aber nur mit 0,91x Echtzeit. Alle Stufen der Leiter kommen aus diesem einen Lauf, also ruckelte auch die 360p-Stufe.
- Elias (17:08): Ab Werk soll bei 1080p Schluss sein, damit nicht jeder Server mit dem Update sofort 4K rechnet.

Entscheidung:
- `DefaultHeight = 1080` für `ClampHeight(null)` und die Standardwerte beider Grenzen. Die Einstellungsseite zeigt „1080p (default)“.
- Der Merker `DirectPlaybackHeightPolicy` hebt nichts mehr an, er wird nur noch auf 2 gesetzt. Eine gespeicherte 1080 bleibt 1080.
- Eine im Feld bewusst gewählte 2160 bleibt erhalten.

Verworfen:
- Alle Stände mit altem Merker pauschal auf 1080 kappen: Das würde auch eine bewusste 4K-Wahl aus dem neuen Feld zurücksetzen. Nötig ist es nicht, weil 2.1.1.0 bis 2.1.1.2 nie veröffentlicht wurden. Live wurde die Anhebung bei Elias nur im Speicher gemacht, seine Datei steht noch auf 1080.
- 4K nur über eine Erkennung der Server-Leiter abschalten: Die Leiter ist eine Einrichtung des Heimservers, das Plugin kennt sie nicht.

## 2026-12-16: GPU-Entpacken ohne Filterkette bekommt eine eigene scale_vaapi-Kette (2.1.1.2)

Ergänzt den Eintrag zu 2.1.1.1 darunter.

Problem: Mit dem gemeldeten Pixelformat entpackt Emby live auf der GPU. Der erste echte Start (16.12. 11:25, Galaxy S25, Emby 4.11.0.20) lief trotzdem die ganze Zeit in der Startstufe 480p. Im Log stand „Adaptive output not fixable (vaapi decoding, filter chain)“.

Ursache: Wenn nichts umzuwandeln ist, baut Emby den Befehl ohne `-filter_complex`. Es mappt `0:0` direkt in `h264_vaapi`. Der GPU-Zweig suchte nur eine vorhandene Kette, die mit `scale_vaapi` beginnt.

Fix: Fehlt die Kette, setzt das Plugin `-filter_complex "[0:0]scale_vaapi@yt=w=W:h=H:format=nv12[yt_out0]"` ein, ersetzt `-map 0:0` durch `-map [yt_out0]` und gibt dem Encoder `-noautoscale`. Für QSV und CUDA geschieht dasselbe mit `scale_qsv` und `scale_cuda`, ohne Test auf echter Hardware. (QSV und `vp9_cuvid` am 23.12. wieder abgeschaltet, 2.1.2.0.) Weiter abgelehnt bleibt ein Befehl mit `-vf`/`-filter:v` oder mit mehreren `-map 0:0`.

Belege: Die Umformung wurde am echten Live-Befehl geprüft, per Reflection gegen die gebaute DLL. Den angepassten Befehl habe ich durch Elias' Wrapper und seine Leiter geschickt (AMD-GPU):
- VP9 1080p60: 4.11.0.20 1,59x
- VP9 gemischt (360p/1080p60/2160p): 4.11.0.20 und 4.11.0.24 je 1,9x
- AVC gemischt: 4.11.0.20 2,3x, 4.11.0.24 2,4x
- Ausgabe fest 1920x1080, keine Fehler

Verworfen: Die Kette nur bei Bedarf über Embys Optionsmodell erzwingen. Das Modell kennt die nötigen Optionen nicht, siehe Eintrag vom 15.12.

## 2026-12-16: Über 1080p nur mit GPU-Entpacken und passender Bitrate, Pixelformat melden, Feld „Maximum quality“ (2.1.1.1)

Ergänzt den Eintrag vom 15.12. darunter.

Problem: Live auf Elias' Server (Emby 4.11.0.20, AMD-GPU, Fire TV) hing mit 2.1.1.0 ein 4K-Video dauernd.

Ursache, belegt im ffmpeg-Log der Wiedergabe:
- Emby entpackte VP9 in Software. Laut Verarbeitungsplan lag das an „The color format (Unknown) is not supported … Decoding this in software instead“: Die Quelle des Plugins hatte kein `PixelFormat`. Das galt für jede YouTube-Wiedergabe, auch für AVC.
- Das Plugin setzte trotzdem 3840x2160 als feste Ausgabe. Die Software-Skalierung rechnete das 1080p60-Bild auf 4K hoch, dann ging es zur GPU, bei nur 4 Mbit/s Zielbitrate.
- Elias' Server-Leiter (`adaptive-live-supervisor`, Schalter `adaptive-hls-youtube-an`) macht aus diesem Bild fünf Ausgaben: 4K und 720p mit h264_vaapi, 540p, 432p und 360p mit libx264.
- Zusammen lief das mit 0,73 bis 0,78x Echtzeit. Ein Video eine Minute vorher lief mit 1080p-Ziel und derselben Leiter mit 1,8x.

Fix:
- Software-Entpacken: Ziel höchstens 1080p (kurze Seite), egal welcher Encoder. Bisher galt die Grenze nur für Software-Encoder.
- Über 1080p nur, wenn Embys Videobitrate es trägt: 2160p ab 10 Mbit/s, 1440p ab 6 Mbit/s. Unbekannte Bitrate begrenzt nicht.
- Die Quelle meldet `PixelFormat = yuv420p` und `BitDepth = 8`. Damit darf Emby auf der GPU entpacken. Damit das stimmt, kommen nur 8-Bit-SDR-Varianten in Frage: VP9 nur Profil 0 (`vp09.00.`), keine PQ/HLG-Varianten. YouTube-AVC ist High Profile 4:2:0 8 Bit.
- Neues Auswahlfeld „Maximum quality“ (Highest/1440p/1080p/720p/480p) auf der Einstellungsseite. Es speichert `DirectPlaybackMaxHeight` und `DirectPlaybackH264MaxHeight`. Es gab bisher keine Stelle in der Oberfläche dafür.

Verworfen:
- Die Leiter auf dem Server für YouTube abschalten: Sie ist Elias' Einrichtung, und ohne das 4K-Ziel läuft sie flüssig.
- 4K ganz entfernen: Mit GPU-Entpacken und passender Bitrate läuft 4K (15.12.: 1,2x mit Embys ffmpeg).
- Die Zielgröße erst nach dem Start an der gemessenen Geschwindigkeit ausrichten: Das bräuchte einen ffmpeg-Neustart mitten in der Wiedergabe, genau das vermeidet der Stufenwechsel.

Lehre: Die 4K-Tests vom 15.12. liefen mit GPU-Entpacken direkt in ffmpeg und ohne Elias' Leiter. Den Weg, den Emby wirklich wählte (Software-Entpacken wegen fehlendem Pixelformat), hatte kein Test. Neue Ausgabewege immer mit dem Befehl prüfen, den Emby live baut, und mit dem Wrapper des Servers.

## 2026-12-15: Bis 2160p über eine VP9-Leiter, adaptiv auch mit GPU-Entpacken (löst die 1080p-Grenze ab)

Problem: Elias will „hoch bis maximale Qualität“ und 4K. Bisher war im Plugin 1080p fest die Obergrenze (`YouTubeDirectQualityPolicy.MaximumHeight`, nur AVC-Varianten). Außerdem blieb die adaptive Qualität auf Servern bei der Startstufe, die das Video auf der GPU entpacken.

Befund (15.12., Embys ffmpeg 4.10.3.0 und 4.11.0.24, AMD-GPU mit Elias' OK):
- YouTubes HLS-Master enthält neben AVC (bis 1080p) VP9-Varianten von 144p bis 2160p. Sie sind fMP4 mit EXT-X-MAP, haben AAC-Ton aus derselben Audiogruppe und dieselben Segmentdauern wie AVC. Alle Init-Teile haben dieselbe Zeitbasis (1/1000).
- Eine gemischte VP9-Playlist (360p → 2160p → 1080p) läuft mit nur dem Init-Teil der Startstufe genauso sauber wie mit einem Init-Teil je Stufe:
  - Software: 1280x720, 2,0x Echtzeit.
  - GPU-Encode in 4K: 3840x2160, 1,3–1,5x Echtzeit.
  - GPU-Entpacken in 4K: 1,2x Echtzeit.
  - In allen drei Fällen keine Lücken, Bild und Ton höchstens 44 ms auseinander, keine GPU-Fehler.
- Mit GPU-Entpacken hilft `-reinit_filter 0` nicht: ffmpeg baut die Kette bei einem Größenwechsel trotzdem neu und scheitert am automatischen Software-Skalierer. Sauber und scharf läuft es mit fester Größe im ersten `scale_vaapi` und `-noautoscale`, für AVC und VP9 auf beiden Versionen.
- 4K komplett in Software (VP9 entpacken, x264 rechnen) schafft mit 4 Kernen nur 0,65x Echtzeit.

Entscheidung:
- **Obergrenze 2160p** (`MaximumHeight`). ~~Ein Merker `DirectPlaybackHeightPolicy` hebt eine gespeicherte 1080 einmal auf 2160 an.~~ Abgelöst durch den Eintrag zu 2.1.1.3: Standard 1080p, 4K nur auf Wunsch.
- **Codec-Familie pro Wiedergabe:** Hat das Video eine VP9-Stufe über der besten AVC-Stufe, und ist der Befehls-Hook da, gilt eine VP9-Leiter, sonst AVC wie bisher. Innerhalb einer Wiedergabe wird nicht zwischen den Codecs gewechselt. Die Startmessung akzeptiert dafür fMP4-Segmente und EXT-X-MAP.
- **Proxy:** Der Proxy reicht den Init-Teil der Startvariante als absolute Upstream-URL weiter und bildet die fMP4-Segmente wie TS-Segmente ab. Der Init-Teil wird bei einem Stufenwechsel nicht getauscht, das ist belegt (siehe oben).
- **Feste Ausgabegröße:**
  - Software-Encoder bleiben bei höchstens 1080p, die Leiter endet dort (`SoftwareMaximumHeight`); grund: die gemessenen 0,65x Echtzeit.
  - GPU-Wege gehen bis 2160p.
  - VAAPI-Entpacken (`-hwaccel vaapi` mit Ausgabeformat vaapi, Kette beginnt mit `scale_vaapi`): Größe in diesen Filter und `-noautoscale` vor den Encoder.
- **VP9 erst ab Emby 4.11:** Embys ffmpeg 5.1 (Emby 4.10.x) stürzt schon beim reinen Lesen von YouTubes VP9-fMP4 ab (Exit 139). Das ist eingegrenzt, ohne Plugin, ohne Umrechnung (`-c copy`), mit einer lokalen Datei aus Init und zwei Fragmenten: in etwa 50 % der Läufe, für 360p, 1080p und 2160p, mit `-threads 1`, mit allen mov-Optionen (editlist, mfra). ffmpeg 8.0 (Emby 4.11) mit denselben Dateien: 0 von 18. Das Plugin kann das nicht umgehen. Darum gilt die VP9-Leiter (und damit 4K) erst ab Emby 4.11; 4.10 behält die AVC-Leiter bis 1080p, adaptiv. Elias' Server läuft auf 4.11.0.20.
- **Neuer Leser:** Holt ffmpeg die Playlist neu (Start, Spulen, Emby-Neustart der Umrechnung), kommt das erste Segment aus der Startvariante, passend zum EXT-X-MAP der Playlist; erst danach wird gewechselt.
- **Intel QSV und NVIDIA (ohne echte Hardware):**
  - Mit Software-Entpacken bekommen auch `h264/hevc_qsv` und `h264/hevc_nvenc` den Software-`scale` vor ihrem Upload, wie bei VAAPI.
  - Mit GPU-Entpacken (`-hwaccel qsv|cuda` und gleichem Ausgabeformat) bekommt der erste `scale_qsv`/`vpp_qsv`/`scale_cuda` die Größe, dazu `-noautoscale`. Die Option `w/h` gibt es in Embys ffmpeg 5.1 und 8.0 für alle drei Filter (`ffmpeg -h filter=…`). (Für QSV und `vp9_cuvid` abgelöst durch den Eintrag vom 23.12., 2.1.2.0: Dort bleibt die Startstufe.)
  - Das Log kennzeichnet diese Wege als „untested“. Andere Formen bleiben bei der Startstufe.
- **Nach dem zweiten Opus-Review:**
  - Hat Embys erster GPU-Skalierer schon eine Zielgröße (Client- oder Bitratenlimit), bleibt sie, und die Leiter endet dort.
  - Ein VP9-Start ist höchstens 1080p, weil der Encoder beim Start noch unbekannt ist.
  - Die alte 1080 wird vor dem Anwenden einer gespeicherten Einstellung migriert, damit eine bewusst gesendete 1080 bleibt.
  - Die Software-Grenze gilt für die kurze Seite (Hochkant-Videos).
- **Bildrate:** bleibt bei 30 fps (`MaximumFrameRate`). 60 fps würden Encoder-Last und Bitrate verdoppeln; die Entscheidung von 2.0.x gilt weiter.

Verworfen:
- AV1 als Leiter: Entpacken ist auf älteren Servern und in Embys Software-Decoder deutlich teurer und nicht getestet. VP9 deckt YouTube bis 2160p ab.
- Mitten im Video zwischen AVC und VP9 wechseln: nicht nötig, weil VP9 die ganze Leiter abdeckt, und ein Codec-Wechsel im selben Strom ist ein unnötiges Risiko.
- Init-Teil je Stufe im Proxy umschalten: Die statische Playlist von ffmpeg kennt nur den Init-Teil vom Start; der Test zeigt, dass er für alle VP9-Stufen reicht.
- 4K in Software zulassen: ruckelt auf normalen Servern (0,65x Echtzeit).

## 2026-12-15: Adaptive Qualität während der Wiedergabe (löst „Während der Wiedergabe nachmessen“ vom 09.12. ab)

Problem: Am 15.12. lief ein Video auf Elias' Fire TV die ganze Zeit in 360p. Die Startmessung war in einem schwachen Moment auf 2,7 Mbit/s gekommen, und das Plugin hielt diese Stufe bis zum Ende. Außerdem meldete das Plugin Emby die Startstufe als Quellgröße. Emby Web begrenzt das Qualitätsmenü nach dieser Breite (`qualityoptions.js`, `videoWidth`), also bot der Client nichts Besseres an. Emby fragt das Plugin auch bei Neustart oder Qualitätswechsel nicht neu, es merkt sich die Quelle. Elias will echte adaptive Qualität.

Befund (15.12., `/root/youtube-abr-20261215`):
- Die AVC-Varianten eines YouTube-Masters (144p bis 1080p) haben gleich viele Segmente, die Grenzen weichen höchstens um ein Bild ab (17 ms), die Zeitstempel sind gleich, und jedes Segment beginnt mit einem I-Bild. Der Ton ist eine eigene Spur.
- Eine aus Varianten gemischte Playlist (360p → 1080p60 → 480p) läuft mit Embys eigenem ffmpeg auf 4.10.3.0 (ffmpeg 5.1) und 4.11.0.24 (ffmpeg 8.0) ohne Lücken. Bild und Ton bleiben so synchron wie beim Lauf mit nur einer Stufe.
- Ohne feste Zielgröße bleibt ffmpeg bei der Größe des ersten Segments. Mit VAAPI bricht es beim ersten Wechsel ab („Impossible to convert … auto_scale“), auch wenn nur `scale_vaapi` eine Größe bekommt.
- Sauber laufen in Software wie mit VAAPI auf beiden Versionen zwei Varianten:
  - Software-`scale` auf die Zielgröße am Anfang der Kette und `-reinit_filter 0` am Eingang;
  - in Software ohne Filterkette `-s:v:0`.
- `scale_vaapi` mit Größe und `-reinit_filter 0` läuft zwar, die 1080p-Stücke werden dabei aber unscharf: Sie gehen durch eine Oberfläche in der Startgröße.

Entscheidung:
- **Melden:** Im nativen HLS-Weg meldet die Quelle die beste kompatible AVC-Variante bis `DirectPlaybackMaxHeight` (Breite, Höhe, Bitrate, Bildrate), Name „YouTube Auto (adaptiv bis …p)“. Die Startstufe bleibt das Ergebnis der Startmessung (mit Nachmessen).
- **Proxy:** Alle Varianten hängen als Gruppe an einer Loopback-Playlist (`YouTubeDirectRangeProxy`). Emby liest die Playlist der Startvariante. Jede Segmentanfrage wird aus der Variante bedient, die der gemessene Durchsatz gerade trägt:
  - Gemessen wird ab dem ersten Byte, geglättet mit 0,6 alt / 0,4 neu, wie beim Start mit 60 % Reserve.
  - Runter sofort, wenn ein Segment mehr als 80 % seiner Spieldauer zum Laden brauchte, ab dem zweiten Segment auch, wenn das Budget die Stufe nicht mehr trägt.
  - Hoch eine Stufe nach zwei guten Segmenten.
  - Vor dem ersten Wechsel prüft das Plugin, dass alle Varianten dieselben Segmentnummern und Dauern haben (höchstens 100 ms Abweichung); sonst bleibt die Gruppe auf der Startstufe.
  - Jeder Wechsel schreibt eine Logzeile „[YT] Adaptive: …p -> …p at segment N (estimate …)“.
- **Feste Größe:** Embys Optionsmodell kennt weder `-reinit_filter` noch `-noautoscale`. Ein Postfix auf `FfmpegCommand.BuildCommandLine` ändert deshalb nur Befehle, deren erster Eingang ein eigenes adaptives Manifest ist:
  - Gibt es eine Filterkette auf `[0:0]` (Encoder libx264/libx265 oder h264/hevc_vaapi), setzt er `scale=B:H,` an ihren Anfang und `-reinit_filter 0` vor diesen Eingang.
  - Ohne Filterkette und mit Software-Encoder setzt er `-s:v:0 BxH`.
  - Bei Hardware-Dekodierung (`-hwaccel`), anderen Encodern oder einer anderen Kettenform bleibt die Gruppe auf der Startstufe. Wechsel sind erst erlaubt, wenn der Befehl angepasst ist.
  - Fehlt der Hook, gilt dasselbe.
- **Ton:** unverändert, eine eigene Spur.
- **Nach Opus-Review (15.12.):**
  - Gemessen wird nur Netzzeit: Schreibzeit an ffmpeg zählt nicht, weil ein langsamer Encoder sonst wie eine langsame Leitung aussieht und die Stufe bis ganz nach unten fiele.
  - Die beste Stufe wird nur gemeldet, wenn der Befehls-Hook installiert ist; sonst bleibt alles wie vorher.
  - Der Befehl wird nur angepasst, wenn der Eingang mit Embys Software-Decoder (`-c:v:0 h264` usw.) gelesen wird und die Kette nicht mit einem GPU-Filter beginnt.
  - Eine fehlgeschlagene oder abgebrochene Prüfung der Varianten zählt nicht als Ergebnis: Es kommt die Startvariante, geprüft wird beim nächsten Segment erneut.
  - Belegt auf Elias' Server: Live-YouTube-Transcodes nutzen genau `-c:v:0 h264` + `format,hwupload,scale_vaapi`. Die umgebaute Form ergibt exakt die auf der GPU getestete Kette.
  - Bewusster Kompromiss: Remux (`copy`) gibt es für Direktquellen mit getrennter Tonspur nicht (seit 2.1.0.3 immer Umrechnung); sollte Emby trotzdem kopieren, bleibt die Startstufe bei gemeldeter Bestgröße.

Verworfen:
- Fest 1080p melden, ohne zu wechseln: Das Menü wäre voll, aber das Bild bliebe auf der Startstufe.
- Emby die Quelle neu öffnen lassen (Neustart mit neuer Messung): Emby fragt das Plugin bei Neustart und Qualitätswechsel nicht neu (belegt), und jeder Neustart wäre eine sichtbare Unterbrechung.
- ffmpeg den ganzen Multi-Variant-Master geben: ffmpeg wählt eine Variante fest und wechselt nicht nach Bandbreite.
- Nur `scale_vaapi` mit Größe: Die höheren Stufen werden unscharf (belegt).
- `-noautoscale`: nicht in Embys Optionsmodell, über den Befehlstext zusätzlich zu `-reinit_filter 0` unnötig.
- Erstes Segment immer in der besten Stufe holen (Encoder-Größe festlegen): Auf schwacher Leitung startet das Video dann sehr spät, und bei VAAPI scheitert der spätere Wechsel trotzdem.


## 2026-12-09: Neue Uploads per RSS-Feed erkennen und nur den betroffenen Ordner füllen (2.1.0.9)

Problem: Neue Videos gefolgter Kanäle erschienen oft erst Stunden später. Emby fragt das Plugin nur beim Kanalscan (`RefreshChannelContent`, Embys Aufgabe „Internet-Kanäle aktualisieren“ oder Plugin-Trigger bei Konfigurationsänderung) und beim Öffnen eines Ordners nie. Dazu hält der Uploads-Cache 55 Minuten.

Entscheidung: `YouTubeUploadWatcher` liest jede Minute die öffentlichen RSS-Feeds aller Kanäle und öffentlichen Playlists, die als Ordner in der Bibliothek stehen (Kanal-Liste, geteilte und eigene Abos, Abos und Playlists des Google-Kontos). Die Feeds kosten keine API-Quota. Bei einer neuen Video-ID verwirft er den Cache dieser Liste und füllt nur deren Ordner mit `FillFolderDirectAsync` (etwa 1 bis 2 Quota-Einheiten), statt einen Kanalscan anzustoßen. Ab 30 Feeds wächst die Runde auf zwei Sekunden je Feed, damit von der Server-IP höchstens eine Feed-Abfrage alle zwei Sekunden an youtube.com geht: Dieselbe IP lädt im Direktmodus die Streams, eine Drosselung träfe auch die Wiedergabe. Elias hat 1 Minute „mitwachsend“ gewählt, fest und ohne Einstellung. Die ID bleibt ausstehend, bis ein Video mit ihr unter dem Ordner liegt (höchstens sechs Füllversuche), weil der Feed ein Video vor der Uploads-Playlist zeigen kann und ausgeblendete Shorts nie erscheinen. Der Stand liegt im Emby-Datenordner, damit nach einem Neustart neue Videos aus der Zwischenzeit erkannt werden, ohne beim ersten Lauf alles auszulösen.

Einschränkungen: Die Feeds liefern seit Dezember 2025 zeitweise 404/500 für aktive Kanäle (Google-Entwicklerforum, Thread 113379). Dann passiert nichts, der Kanalscan bleibt der Rückfall. Ein Playlist-Feed zeigt nur die ersten 15 Einträge in Playlist-Reihenfolge und bemerkt daher nur Neues oben in der Liste. Bei Sortierung nach Aufrufen oder Bewertung (`search.list`, 24 h Cache) bleibt der Kanalordner beim gecachten Stand.

Verworfen:
- WebSub/PubSubHubbub (Push von YouTube): braucht eine öffentlich erreichbare Callback-URL je Emby-Server und regelmäßige Erneuerung der Abos; für die meisten Installationen hinter NAT nicht nutzbar.
- Uploads-Cache verkürzen oder öfter scannen: kostet bei jedem Scan Quota für alle Kanäle, auch ohne neues Video.
- `playlistItems` als Poll statt RSS: 1 Einheit je Kanal und Runde, bei 150 Abos im Minutentakt über 200.000 Einheiten am Tag.
- Fest 1 Minute für alle Feeds: bei 150 Abos plus Playlists dauerhaft mehrere Anfragen pro Sekunde an youtube.com.
- Bei neuem Video einen Kanalscan anstoßen: liest alle Kanäle neu (Quota, Minuten Laufzeit) und wartet hinter laufenden Scans.

## 2026-12-09: Emby 4.11 (.22/.24): Plan-Ablehnung durchreichen, persönliche Ordner per Momentaufnahme, Trailer-Umrechnung, Web-Ordner ohne DashboardUIPath

Problem: Im Test gegen die Beta 4.11.0.24 brach jede Wiedergabe mit HTTP 500 „YouTube direct playback is unavailable“ ab, persönliche Ordner waren abgeschaltet („Personal catalog visibility unavailable“). Auf allen 4.11-Versionen (.22 und .24) scheiterten native Trailer mit 500 („audio/video input synchronization could not be verified“), und ohne Direktmodus bekam `app.js` keinen Cache-Token.

Ursachen (belegt mit Reflexions-Sonde, Dekompilat .22 gegen .24 und Diagnosezeilen in Wegwerf-Containern):
- Wiedergabe: 4.11.0.24 prüft bei `IsPlayback=true` ohne `CurrentPlaySessionId` neu `ValidateDevice` (Geräte-/Planfreigabe) und antwortet sonst mit `ErrorCode = PlanLimitExceeded` ohne Quelle. Das ist Embys eigenes Verhalten: Ein .24 ohne YouTube-Plugin liefert für einen lokalen Film dasselbe. Das Plugin fand dann seine Quelle nicht und warf 500 statt Embys Grund.
- Persönliche Ordner: Harmony kann in .24 keine einzige Methode des verschleierten LibraryManager kopieren („Unexpected null … DMD<…>“, auch bei `GetItemList`, `GetStudios` usw.; der Typname enthält `,`, `+` und `\`; Nachtrag 24.12.: Allein das Plus ist schuld, siehe „Pluszeichen in Embys Klassennamen“). Auf .22 und 4.10 klappt der Patch auf `SetUserAndParents`. Repository, View- und DTO-Dienst lassen sich in .24 patchen.
- Trailer: 4.11 hat eine zweite Überladung `EncodingHelpers.TryVideoStreamCopy(state, ffmpegManager)`, und Emby ruft nur diese auf. Der Prefix aus 2.1.0.3 hing an der Ein-Argument-Form, lief nie, Emby kopierte das Video (`OutputVideoCodec = copy`), und der Sync-Guard brach ab.
- `app.js`: Der Prefix auf `WebAppService.Get` liest den Web-Ordner über `DashboardUIPath`. Diesen Namen gibt es in 4.11 nicht mehr (in 4.10.3 schon), also wurde kein Web-Modul gepatcht.

Entscheidung:
- Hat Embys Antwort einen `ErrorCode` und keine Quelle, gibt das Plugin sie unverändert weiter und loggt den Grund. Embys Plan-Prüfung wird weder umgangen noch gepatcht. Sonst bleibt es beim fail-closed 500, jetzt mit einer Diagnosezeile (Anzahl, IDs, Protokoll und Spurarten der Quellen, keine Pfade oder URLs).
- Scheitert der Patch auf `SetUserAndParents`, setzt das Plugin den Ausschluss im WHERE-Builder des Repositorys (`GetWhereClauses`, die Stelle, die `ExcludeItemIds`/`ExcludeParentIds` in SQL übersetzt). Dort laufen schon Datenbank-Lesevorgänge, und ein zweiter Lesezugriff hat 2.1.0.5 den Server blockiert. Der Prefix liest deshalb nichts und fragt auch keine Benutzerrechte ab: Ein Timer berechnet alle 15 s außerhalb jeder Abfrage die Kanalordner und die Ausschlussliste jedes bekannten Nutzers und tauscht beides in einem Schritt aus (nach Opus-Review; der erste Entwurf rechnete die Liste im Prefix und konnte eine veraltete Liste zwischenspeichern). Ein neuer Nutzer oder Kanal stößt sofort eine neue Aufnahme an; Läufe überlappen nicht. In diesem Fenster kann ein neuer oder gerade entzogener Ordner im SQL-Filter fehlen. View- und DTO-Hooks prüfen aber jedes Element ungecacht und verbergen ihn weiter.
- Der Video-Kopier-Prefix sitzt auf allen `TryVideoStreamCopy`-Überladungen mit Zustand als erstem Argument (höchstens zwei, sonst bricht die Einrichtung ab). Die Sync-Prüfung loggt bei Abbruch die Stufe.
- Den Web-Ordner nimmt das Plugin aus `DashboardUIPath`, sonst aus einem String-Member des Dienstes, der auf einen Ordner mit `app.js` und `index.html` zeigt, sonst aus `dashboard-ui` neben den Server-Dateien. Die Guard-Prüfung für den Token bleibt unverändert.

Verworfen:
- Die Plan-Prüfung umgehen (eigene `CurrentPlaySessionId`, Patch an `ValidateDevice`): greift in Embys Lizenzlogik ein. Im Test setzte nur das Testskript `CurrentPlaySessionId` in der Anfrage, um hinter die Prüfung zu kommen; das Plugin tut es nicht.
- Bei fehlender Quelle auf den YouTube-Player ausweichen: Der Direktmodus fällt nie still auf eine Watch-URL zurück.
- Prefix auf alle 26 Aufrufer von `SetUserAndParents`: geprüft, in .24 ist kein einziger patchbar (gleicher Fehler).
- Im WHERE-Builder live lesen wie `GuardQuery`: Verschachtelter Lesezugriff im offenen Lesevorgang, genau das Muster des Server-Hängers von 2.1.0.5.
- Persönliche Ordner auf .24 abgeschaltet lassen: sicher, aber Elias will die Funktion auf der Beta.
- Web-Ordner fest auf `/system/dashboard-ui`: stimmt nicht für Windows, macOS, Synology und einen eigenen `DashboardSourcePath`.

Beleg (Wegwerf .24, .22, 4.10.3.0, Cache-Kopie, Höhe auf 720p begrenzt, weil die Container ohne GPU in Software umrechnen; .24 mit `CurrentPlaySessionId` im Testskript): Kanalvideos 0/300 s und Trailer Stalker/dQw4w9WgXcQ 0/60/100 s mit Bild/Ton-Abstand höchstens 0,02 s auf allen drei; persönlicher Ordner nur für den Besitzer sichtbar; `app.js` mit Direktmodus aus 5 Tokens, `plugin.js` gepatcht; Kapitel, eingebrannte Untertitel an/aus, Musik, Guide 13/13, Update-Check, kein Hänger.

## 2026-12-15: Schwache Startmessung einmal wiederholen

Problem: Elias sah am 15.12. ein Video am Fire TV in 360p, obwohl es 1080p anbot. Log: „measured 2.7 Mbit/s over 305 KB (first byte 309 ms, total 1201 ms), budget 1.6 Mbit/s“, „selected 360p30, best compatible 1080p“.

Ursache: Die einzige Startmessung lief an ihre Frist, YouTube lieferte in diesem Moment langsam. Die Leitung war nicht ausgelastet (92 Mbit/s eingehend). Von 9 Starts seit 09.12. war es der einzige unter 3 Mbit/s Budget. Ein einzelner Ausreißer legte das ganze Video fest, weil nur beim Start gemessen wird.

Entscheidung (Elias, 15.12.): Landet die Wahl unter 720p, obwohl die Quelle 720p oder mehr anbietet, misst das Plugin sofort ein zweites Mal und nimmt den besseren Wert. Das gilt für gemessene Werte und für Fallbacks wegen Frist, zu wenig Daten oder fehlgeschlagener Probe, nicht für Kapazitätsgrenzen. Die zweite Messung ersetzt den Cache-Eintrag der Route und wird von allen Wartenden geteilt; ein bereits wiederholter Wert wird bis zum Ablauf nicht erneut gemessen. Kosten: bis 1,8 s längerer Start, nur in diesem Fall.

Verworfen:
- Allen YouTube-Videos fest 1080p melden ohne Änderung der Quelle (Elias' Frage): Emby bekäme weiter 360p, hielte es für 1080p und würde hochrechnen, ohne dass das Bild besser wird.
- Reserve senken oder Mindeststufe 720p: führt bei wirklich schwacher Leitung zu Rucklern.
- Umschalten während der Wiedergabe: gewünscht (Elias, 15.12.), aber ein eigener, größerer Schritt; dieser Eintrag ersetzt ihn nicht.

## 2026-12-09: Startmessung der Auto-Qualität ohne Verbindungsaufbau, größere Probe, Logzeile pro Start

Problem: Elias sah gelegentlich Starts in 480p, obwohl „Automatisch“ und 1080p eingestellt waren. Im Log stand dazu nichts.

Ursache: `YouTubeSourceBudget` misst nur beim Start und nach dem Spulen, mit höchstens 512 KiB. Die Zeit lief ab vor der Anfrage, Verbindungsaufbau, TLS und Wartezeit bis zum ersten Byte zählten also als langsame Übertragung. Bei 512 KiB macht das einen großen Teil der Messzeit aus. Belegt am Server (25.11. bis 09.12.): 24 Starts, 2 davon 480p, keiner mit Fallback-Zeile; ein zu niedriger Messwert erzeugte keine Logzeile. Stichprobe am 09.12.: 512 KiB in 0,84 s, davon 0,32 s bis zum ersten Byte, während nzbdav rund 395 Mbit/s zog. Die ausgelastete Leitung ist vermutlich der Hauptgrund, die Messmethode verstärkt ihn.

Entscheidung (Elias, 09.12.): HLS-Probe bis 2 MiB, Durchsatz ab dem ersten Datenblock (bei zu kurzer Probe der bisherige Gesamtwert, der höhere gilt). Der adaptive Weg holt erst 64 KiB ungemessen und misst dann bis zu 1 MiB auf derselben Verbindung. Fristen (1,8 s gesamt), 40 % Reserve und 90 s Gültigkeit bleiben. Jeder Start loggt gewählte Stufe, beste kompatible Stufe und Budget oder Fallback-Grund, jede Messung den Durchsatz.

Verworfen:
- Reserve von 40 % senken: macht echte Engpässe häufiger zu Rucklern, die Messmethode war das größere Problem.
- Während der Wiedergabe nachmessen und hochschalten: Der native HLS-Master hat nur eine Stufe, Emby müsste die Quelle neu starten. Großer Umbau mit Unterbrechung. (Abgelöst am 15.12. durch „Adaptive Qualität während der Wiedergabe“: Der Proxy wechselt die Variante pro Segment, ohne Neustart.)
- Immer 1080p ohne Messung: bei wirklich schwacher Leitung ruckelt es dann, statt sauber in 480p zu laufen.
- Frist verlängern: verzögert jeden Start, auch wenn die Leitung frei ist.

## 2026-12-09: Guide-Bilder in doppelter Auflösung, ohne Hochskalieren, mit ETag statt Tages-Cache

Problem: Elias fand die Bilder im Setup-Guide „mega verpixelt“. Nach einem Update zeigte sein Browser außerdem noch die alten Bilder, auch mit Strg+F5.

Ursache: Die Screenshots waren 1:1 aufgenommen (480 bis 800 px breit), teils als JPEG und auf 128 Farben reduziert. Das CSS setzte `width: 100%` bis 920 px, der Browser zog sie also bis auf fast das Doppelte hoch. Der Bild-Endpunkt schickte `Cache-Control: public, max-age=86400` bei unveränderten Dateinamen, daher galten alte Bilder einen Tag lang als frisch.

Entscheidung: Die Bilder sind mit 1,5- bis 2-fachem Seitenzoom aufgenommen und verlustfrei als PNG ohne Farbreduktion gespeichert. Das CSS skaliert nur noch herunter (`width: auto; max-width: min(100%, 920px)`). Der Endpunkt schickt `Cache-Control: no-cache` und ein ETag aus der `ModuleVersionId` der DLL und dem Dateinamen. Der Browser fragt bei jedem Öffnen nach und bekommt `304`, bis eine neue DLL ausgeliefert wird. Nachtrag: Mit Elias’ OK wurden danach alle API-Schlüssel-Bilder (1 bis 8) in einem Durchgang mit einem Wegwerf-Schlüssel neu aufgenommen, damit sie einheitlich sind; der Schlüssel ist gelöscht. Schritt 2 führt jetzt über „Create credentials → Help me choose“ im Credentials-Tab, weil das alte Hinweisbanner nur in Projekten ohne Schlüssel erscheint.

Verworfen:
- Versions-Token `?v=` im JavaScript: Testbuilds behalten dieselbe Plugin-Version, außerdem kann die Konfigurationsseite selbst aus dem Cache kommen.
- Dateinamen pro Version ändern: Jeder Bildwechsel müsste HTML und Ressourcen gleichzeitig umbenennen.
- Hochskalieren mit Schärfefilter: macht Text nicht lesbarer, nur körniger.

## 2026-12-09: Setup-Guide für die Google-Anmeldung mit Screenshots, Direktlinks und Branding-Links

Problem: Bei Elias blieb der OAuth-Client im Status „Testing“ (Anmeldung läuft nach 7 Tagen ab). „App veröffentlichen“ war ausgegraut mit dem Hinweis, die Seite „Branding“ sei unvollständig, obwohl alle als Pflicht markierten Felder (App-Name, Support-E-Mail, Entwickler-E-Mail) gespeichert waren.

Ursache: Google verlangt fürs Veröffentlichen zusätzlich „Startseite der Anwendung“ und „Link zur Datenschutzerklärung“ samt ihrer Domain unter „Autorisierte Domains“. Die Felder sind im Status „Testing“ nicht als Pflicht markiert, die Fehlermeldung nennt sie nicht. Belegt am 09.12.2026 in Elias' Console: Nach dem Eintragen von Repo-Link, `docs/GOOGLE_SIGNIN.md` und `github.com` wurde der Knopf sofort aktiv, danach stand der Status auf „In production“. Dieselbe Beschreibung gibt es mehrfach im Google-Developer-Forum ohne offizielle Antwort.

Entscheidung: Der Setup-Guide nennt die beiden Links und die Domain ausdrücklich und schlägt die Plugin-Seiten auf GitHub vor. Jeder Schritt hat einen Direktlink in die Google Auth Platform und einen Screenshot (englische Console, E-Mail, Client-ID und Secret geschwärzt). Das gelbe Banner „requires verification“ wird als ignorierbar erklärt (bis 100 Nutzer ohne Prüfung).

Verworfen:
- Platzhalter-URLs (z. B. `example.com`): Google verlangt, dass die Domain autorisiert ist, und eine fremde Domain wäre irreführend.
- Eine eigene Datenschutzseite pro Nutzer verlangen: für einen Haushalts-Client unnötige Hürde; `GOOGLE_SIGNIN.md` beschreibt schon, welche Daten das Plugin speichert.
- Screenshots in der deutschen Console: Der übrige Guide und die Plugin-Oberfläche sind englisch.

## 2026-12-08: Abos im Google-Konto zeigen die Upload-Liste statt Videos/Shorts/Live

Problem: Im ersten Test auf Synology DSM 7.2 (Emby 4.10.2, 150 Abos) waren abonnierte Kanäle mit Shorts oder Live leer: Der Kanal zeigte die Unterordner „Videos“ und „Shorts“, beide ohne Inhalt. Kanäle ohne Shorts/Live funktionierten.

Ursache: Emby füllt Kanalordner nur beim Einlesen (`RefreshChannelContent`) bis zur Tiefe `ContentRefreshDepth`, für persönliche Ordner 4, und fragt das Plugin beim Öffnen eines Ordners nicht. Belegt mit den Log-Zeilen von 2.1.0.8: Beim Einlesen lieferte jeder Kanal entweder Videos (`0 folders, 60 videos`) oder zwei Unterordner (`2 folders, 0 videos`). Für die Unterordner gab es keinen einzigen Aufruf, auch nicht beim Öffnen durch den Nutzer. Im Kontoordner liegen diese Videos auf Ebene 5 (Wurzel, Konto, Subscriptions, Kanal, Videos).

Lösung: Ein Abo verweist auf die Upload-Playlist des Kanals (`UU…`, abgeleitet aus der Kanal-ID). Die Videos liegen damit auf Ebene 4. Shorts sind enthalten, wenn Shorts eingeschaltet sind. Das spart pro Kanal und Einlesen die Abfragen der Shorts- und Live-Seiten.

Lehre: Bei Embys Kanälen bestimmt die Einlesetiefe, was sichtbar wird. Jede zusätzliche Ordnerebene muss gegen `ContentRefreshDepth` geprüft werden.

Verworfen:
- `ContentRefreshDepth` auf 5 erhöhen: Jedes Einlesen hätte dann für alle 150 Abos zusätzlich Shorts- und Live-Seiten abgefragt und für jeden Unterordner eigene Listen geladen, also etwa doppelt so viel Quota und Laufzeit, nur für die Aufteilung.
- Inhalte beim Öffnen nachladen: Emby ruft das Plugin dabei nicht auf (siehe Log); ein eigener Nachladeweg wäre ein Eingriff in Embys Kanalverwaltung.

## 2026-12-08: Optionale Google-Anmeldung über den OAuth-Gerätefluss

Anlass: Nutzer wollen ihre eigenen YouTube-Abos, Playlists und „Mag ich“-Videos sehen, ohne Kanäle von Hand unter **My YouTube** einzutragen. Bisher galt „keine Google-Anmeldung“ (README); das ist eine bewusste neue Richtung, daher standardmäßig aus.

Entscheidung:
- Gerätefluss („TV and Limited Input devices“, `oauth2.googleapis.com/device/code` und `/token`). Ein Heimserver hat keine öffentliche Redirect-URL; beim Gerätefluss gibt der Nutzer einen Code auf `google.com/device` ein, der Server fragt im Abstand von `interval` nach (`slow_down` erhöht um 5 s). Google erlaubt für diesen Fluss ausdrücklich `youtube.readonly` (Liste „Allowed scopes“ der Google-Doku). Nur dieser Lese-Scope wird angefragt.
- Jeder Admin legt einen eigenen OAuth-Client im Projekt seines API-Schlüssels an, wie heute den Schlüssel. Client-ID und -Geheimnis stehen in der Plugin-Konfiguration; das Geheimnis dieses Client-Typs gilt laut Google nicht als geheim, wird aber wie der API-Schlüssel von keiner Nutzer-API zurückgegeben. Der Zustimmungsbildschirm muss auf „In production“ stehen: Im Status „Testing“ laufen Refresh-Tokens nach 7 Tagen ab.
- Das Refresh-Token liegt im vorhandenen verschlüsselten Profilspeicher (`YouTubePersonalProfiles.SetGoogleAccount`, neue optionale Felder, Dokumentversion bleibt 1). Zugriffstoken nur im Speicher, Erneuerung 5 Minuten vor Ablauf. `invalid_grant` markiert die Anmeldung als abgelaufen statt sie zu löschen; die Seite fordert zur neuen Anmeldung auf.
- Ein Ordner „My YouTube account“ je angemeldetem Nutzer mit Abos, Playlists und „Mag ich“ (IDs `personal_x_<scope>_acct_…`). Er ist immer nur für den Besitzer sichtbar, auch im Modus `Shared`: Kontodaten sind privat. Videos darin tragen kein Studio (wie bei eigenen Abos). Die Anfragen laufen in einem `YouTubePersonalRequestContext` mit Bearer-Token; damit gelten Cache-Namespace pro Nutzer und „kein Plattencache“ unverändert. Bestehende Ordnerbauer (`GetStandardFolderAsync`, `LoadMediaFolderAsync`) werden mit dem Platzhalterschlüssel `oauth` wiederverwendet, den `GetJsonAsync` durch den `Authorization`-Header ersetzt.
- Konfigurationshash und Wurzel-Stempel ändern sich nur, wenn die Anmeldung eingeschaltet bzw. ein Konto verbunden ist; bestehende Installationen werden beim Update nicht neu aufgebaut.

Belegt ist nur, was der Code tut; nicht belegt ist ein Lauf gegen Google und Emby. Beim Schreiben war kein .NET-SDK installiert, der Build wurde nicht ausgeführt.

Verworfen:
- Loopback-Redirect (`http://127.0.0.1:<port>`): Der Browser des Nutzers läuft nicht auf dem NAS, der Redirect erreicht den Server nicht.
- Copy-Paste-Code („out-of-band“, `urn:ietf:wg:oauth:2.0:oob`): von Google 2022 abgeschaltet.
- Redirect auf die Emby-URL: setzt eine feste, bei Google eingetragene HTTPS-Adresse voraus, die Heimserver meist nicht haben.
- Ein mitgelieferter OAuth-Client des Plugin-Autors: Alle Installationen teilten sich Quota und Verifizierung; Google verlangt für sensible Scopes eine Prüfung des Herausgebers.
- Scope `youtube` (Schreibzugriff): nicht nötig und ein größeres Risiko bei einem gestohlenen Token.
- „Später ansehen“ und Verlauf: Die API liefert für `WL`/`HL` seit 2016 leere Listen (Revision History, 2016 und 2020). Es gibt keinen Ordner dafür; der vorhandene Weg über eine kopierte Playlist (`WatchLaterPlaylist`) bleibt.
- Abos automatisch in die persönliche Kanalliste übernehmen: würde die 100-Kanäle-Grenze und die Shared/OwnUser-Regeln vermischen; der getrennte private Ordner ist einfacher zu prüfen.

## 2026-12-08: Synology DSM 7: verlinkter Datenpfad und `noexec`-`/tmp` für Harmony

Anlass: Auf Synology DSM 7.2 (Emby 4.10.2, .NET 8) lieferte `GET /YouTubePlugin/MySettings` immer 503 `SettingsUnavailable`. Zusätzlich scheiterten alle Harmony-Hooks mit `DllNotFoundException`.

Ursache (503): Emby startet dort mit `-programdata /var/packages/EmbyServer/var`, und das ist unter DSM 7 ein Symlink auf `/volume1/@appdata/EmbyServer`. `PrivateFiles.NoLinkedAncestors` prüft jeden Vorfahren bis `/` und warf deshalb bei jedem Start `StorageError`; `YouTubePersonalProfiles.Current` blieb `null`. Der Grund stand nie im Log, weil `Plugin` den Speicher im Konstruktor öffnet, bevor Embys Logger verdrahtet ist.

Entscheidung:
- `Initialize` löst Symlinks im von Emby gelieferten Datenpfad einmal auf (`ResolveLinks`), bevor `youtube-personal` angehängt wird. Dieser Pfad ist Host-Konfiguration und damit vertrauenswürdig; ab dem aufgelösten Pfad abwärts bleibt die Link-Prüfung unverändert streng.
- `TryInitialize` merkt sich den Fehler, `YouTubePersonalStartup.Run` versucht es erneut und schreibt Typ und Meldung ins Server-Log.
- Vorsorglich: `NativeLibC` registriert einen `DllImportResolver`, der `libc` auf `libc.so.6` abbildet (dort fehlt das unversionierte `libc.so`), für dieses Plugin und für das eingebettete Harmony/MonoMod. Hook-Fehler loggen jetzt die innerste Ausnahme mit Meldung statt nur `TargetInvocationException`.

Ursache (Hooks): Das Log mit der neuen Meldung zeigte `Unable to load shared library '/tmp/mm-exhelper.so.XXXXXX' … failed to map segment from shared object`. Harmony 2.3+ enthält MonoMod.Core; dessen `LinuxSystem` schreibt einen nativen Ausnahme-Helfer fest nach `/tmp/mm-exhelper.so.XXXXXX` (`TMPDIR` wird ignoriert) und lädt ihn per `dlopen`. DSM hängt `/tmp` mit `noexec` ein, also schlägt jeder Patch fehl. `libc` war nicht die Ursache.

Entscheidung (Hooks): `HarmonyNativeHelper.EnsureLoaded` läuft in `EmbeddedDependencyLoader.LoadHarmonyAssembly` vor dem ersten Patch. Nur wenn `/proc/self/mountinfo` für `/tmp` `noexec` meldet und MonoMod noch keine Plattform hat, baut es die Plattform wie `PlatformTriple.CreateCurrent` Schritt für Schritt (`CreateCurrentSystem`, `CreateCurrentArchitecture`), schreibt den Helfer aus Harmonys eigener Ressource (`exhelper_linux_x86_64.so` bzw. `_arm64`) nach `<DataPath>/youtube-native/`, lädt ihn mit `PosixExceptionHelper.CreateHelper`, legt ihn in `LinuxSystem.lazyNativeExceptionHelper` ab, erzeugt danach die Runtime und setzt `PlatformTriple.lazyCurrent`. Die Datei wird nach dem Laden gelöscht. Alle Zugriffe gehen per Reflection auf die eingebettete Harmony-2.4.2-Fassung; passt ein Member nicht, bleibt MonoMods Standardverhalten.

Ergebnis: Mit dem Build auf DSM 7.2 lädt **My YouTube** wieder (vom Nutzer bestätigt, `MySettings` antwortet 200). Der Hook-Fix ist in einem Container mit `--tmpfs /tmp:noexec` gegen Harmony 2.4.2 geprüft: ohne Fix exakt der DSM-Fehler, mit Fix gelingt der Patch, es bleibt keine Datei zurück; mit normalem `/tmp` greift der Fix nicht ein. Auf dem NAS selbst ist der Hook-Fix noch nicht geprüft.

Verworfen:
- Die Link-Prüfung ganz abschalten oder nur unter `youtube-personal` prüfen: Ein Link unterhalb des Datenpfads bliebe dann unbemerkt; die Prüfung schützt genau davor.
- `realpath` per P/Invoke: wieder abhängig von `libc`; `FileSystemInfo.ResolveLinkTarget` reicht ab .NET 6.
- `TMPDIR` umsetzen (im Prozess oder als Umgebungsvariable des Pakets): MonoMod liest es nicht, im Container nachgewiesen.
- Erst MonoMods Standardweg versuchen und bei `DllNotFoundException` nachbessern: Ein gescheitertes `PlatformTriple.Current` lässt sich danach nicht mehr ersetzen.
- `PlatformTriple.SetPlatformTriple`: wirft in 2.4.2 „already initialized“, gerade wenn noch keine Plattform gesetzt ist (IL: `brtrue` vor `ThrowTripleAlreadyExists`).


## 2026-12-08: Update-Hinweis und Update-Knopf im Plugin (2.1.0.7)

Anlass: Elias will, dass Nutzer des Plugins ein neues GitHub-Release mitbekommen und es möglichst selbst einspielen können. Bis 2.1.0.6 gab es nur ein rotes Abzeichen ganz unten auf der Einstellungsseite. Der Browser fragte GitHub dafür direkt ab. Wer die Seite nicht öffnete, sah nichts, und das Einspielen blieb Handarbeit.

Entscheidung (Elias, 08.12.2026, Variante "Hinweis + Update-Knopf"): Der Server prüft einmal täglich `releases/latest` und schreibt je neuer Version einen Eintrag ins Emby-Aktivitätsprotokoll. Die Einstellungsseite zeigt oben eine Update-Karte mit "Install update". Der Knopf lädt die DLL aus dem Release, prüft Größe, den SHA-256-Wert aus GitHubs Asset-Angabe (`digest`) sowie Assembly-Name und Version und ersetzt dann die Plugin-Datei. Emby bekommt `NotifyPendingRestart`. Den Neustart löst der Admin selbst aus ("Restart Emby now", mit Hinweis auf laufende Wiedergaben). Fehlt der SHA-256-Wert, bietet die Seite nur den Link zum Release.

Ergebnis: Auf einem Wegwerf-Emby 4.10.3 (Linux/Docker) mit einer Testfassung 2.1.0.0 zeigte die Seite "Update available: 2.1.0.5". Nach zwei Minuten stand der Eintrag im Aktivitätsprotokoll. Der Knopf hat das echte Release V2.1.0.5 geladen, und der Neustart über die Seite lief durch. Danach meldete Emby das Plugin als 2.1.0.5, und die Datei hatte denselben SHA-256-Wert wie das Release-Asset. Nicht geprüft sind Windows (Dateisperre, dafür der Umbenennen-Rückweg) und macOS.

Verworfen:
- Vollautomatisch einspielen und neu starten: Ein öffentliches Plugin darf fremden Servern weder ungefragt neuen Code laden noch Wiedergaben abbrechen.
- Nur den Hinweis verbessern: Elias wollte ausdrücklich das Selbst-Update.
- Auf Embys eigene Plugin-Updates warten: Das Plugin steht nicht in Embys Katalog, deshalb zeigt Emby dafür nie ein Update an.
- Weiter im Browser bei GitHub fragen: Dann erreicht der Hinweis das Aktivitätsprotokoll nicht. Außerdem hätten Seite und Server zwei Quellen für dieselbe Antwort.
- Eine Sicherung der alten DLL behalten: Alle Versionen liegen als Release auf GitHub (Elias, 29.11.2026). Nur unter Windows bleibt sie bis zum nächsten Start als `.replaced` liegen, weil die geladene Datei dort nicht überschrieben werden kann.

## 2026-11-29: View-Hook liest Elternordner über die laufende Datenbankverbindung (2.1.0.5)

Anlass: Seltener Server-Hänger. Bibliotheksanfragen (`/Views`, `/Items`, `/Studios`) blieben bei 0 % CPU stehen, nur `/System/Info` antwortete. Auf Wegwerf-Emby 4.10.2 (nur dieses Plugin) und 4.11.0.20 (mit MediathekOrder, NativeFixes und ModelCompat) ließ er sich mit Neustart plus 8 parallelen Abfrageschleifen jeweils in der ersten Runde auslösen. Belegt per Speicherabzug (createdump, `dotnet-dump clrstack -all`): Auf 4.10.2 warteten 72 Threads auf eine Verbindung, 64 davon in `ViewsPostfix → CanSee → LibraryManager.GetItemById`; auf 4.11.0.20 dasselbe Muster. Der frühere Verdacht `GuardQuery` stimmte nicht: Seine Threads waren dort nur Wartende mit `IDataContext = null` (aus `GetStudios`), keine Halter.

Ursache: `UserViewsService.Get` öffnet einen Lese-Kontext (`GetReadDataContext`) und reicht ihn bis `UserViewManager.GetUserViews(…, IDataContext, …)` durch. `CanSee` ging dort die Elternkette mit `GetItemById` ab, und das holt eine zweite Lese-Verbindung. Embys Pool (`PooledDatabaseConnectionManager`) gibt einem Schreiber erst Zugriff, wenn er alle Lese-Verbindungen eingesammelt hat (`WaitForWriteAccess` nimmt jede einzeln). Ein Schreiber, der nach dem Neustart wartet (zum Beispiel `SetNamedValue` am Ende geplanter Aufgaben), nimmt die freien Verbindungen. Die View-Anfragen halten den Rest und warten auf eine zweite. Damit wartet jeder auf jeden, dauerhaft. Das ist dieselbe Fehlerklasse wie beim Kanal-ID-Lookup in `GuardQuery` (2.0.13), nur im View-Hook.

Entscheidung: `ViewsPostfix` nimmt den `IDataContext` und das `CancellationToken` von `GetUserViews` mit (Harmony-Parameter `__3`/`__4`, per Index, weil 4.11 Namen verschleiert). `CanSee` liest die Eltern dann mit `ILibraryManager.GetItemById(id, IDataContext)` über genau diesen Kontext: erst Embys Item-Cache, sonst dieselbe Verbindung (`GetItemByIdInTransaction`), so wie Embys eigenes `UserRootFolder.GetCachedChildrenForUser`. Ohne Kontext (DTO-Hooks, Studios-Pfad, Home-Zeilen über `GetUserViews(query)`) bleibt es bei `GetItemById(id)`. Die erste Fassung las die Eltern mit `GetItemList(ItemIds = [id])`. Das lief ebenfalls über die richtige Verbindung, aber ohne Cache und über den eigenen Abfrage-Hook. Das Opus-Review hat die passendere Überladung gefunden. Die DTO-Hooks haben keinen Kontext-Parameter. In Embys API (4.10.2 dekompiliert: `ItemsService`, `UserLibraryService`) entstehen die DTOs erst nach dem `using` des Lese-Kontexts, und im Speicherabzug war kein DTO-Hook unter den Wartenden. Für alle denkbaren Aufrufer ist das nicht bewiesen.

Ergebnis: Ich habe denselben Lasttest gefahren, also einen Neustart und danach 8 parallele Schleifen über Views, Items, Suche und Studios mit zwei Nutzern. Mit 2.1.0.4 hing der Server in 10 von 10 Runden auf 4.10.2 und in 10 von 10 auf 4.11.0.20. Mit 2.1.0.5 hing er in 0 von 15 Runden auf 4.10.2 und in 0 von 15 auf 4.11.0.20. Die Views beider Nutzer und die Leck-Prüfung waren identisch: Der persönliche Ordner erscheint nur beim Besitzer. Trailer und ein Kanalvideo starten auf beiden Versionen ohne Versatz. Mit `ShowRootFoldersAtTopLevel` (Kanalordner als Views, Elternteil ist der Channel) waren die Views mit und ohne `AllowDynamicChildren` für beide Nutzer gleich. Die Fassung mit `GetItemById(id, context)` lief danach erneut auf frischen Wegwerf-Instanzen 4.10.2 und 4.11.0.20, jeweils mit `ShowRootFoldersAtTopLevel`. Ergebnis: 0 von 10 und 0 von 10 Runden mit Hänger, Views identisch zu 2.1.0.4, Trailer und Kanalvideo laufen ohne Versatz, 0 Plugin-Fehler.

Verworfen:
- Ergebnis von `GetItemById` im Plugin zwischenspeichern: Die Prüfung verzichtet bewusst auf Caches, damit neue Ordner und geänderte Rechte sofort gelten (siehe Kopf von `YouTubePersonalVisibility`). Ein leerer Cache nach dem Neustart wäre außerdem genau der Moment des Hängers.
- `GetItemList(ItemIds = [id])` mit Kontext (erste Fassung): hängt nicht, umgeht aber Embys Cache und liefert neue Instanzen statt der gecachten.
- Die Sichtprüfung der Views ganz in `GuardQuery` verlegen: Das ändert die Semantik (fremde Wurzeln, verwaiste Präfixe) mehr als nötig.

## 2026-11-29: HLS-Segmente über den Loopback-Server statt direkt durch Embys ffmpeg (2.1.0.4)

Anlass: Im Regressionstest von 2.1.0.3 (Wegwerf 4.10.2 und 4.11.0.20) war das Spulen auf 5:00 in etwa 4 von 30 Läufen versetzt, Bild gegen Ton 1,7 bis 4,7 s. Ursache aus den ffmpeg-Logs: Embys ffmpeg scheitert gelegentlich am TLS-Handshake zu einzelnen YouTube-Segmenten (`mbedtls_ssl_handshake returned -0x6e/-0x7100`, „Failed to open segment 61 of playlist 0“). Sein HLS-Reader überspringt ein solches Segment still. Beim Video mit getrenntem Audioeingang springt dann nur das Bild weiter.

Entscheidung: Die privaten Wrapper-Manifeste verweisen auf `YouTubeDirectRangeProxy` (`/hlsm/…`). Der Proxy liest YouTubes Media-Playlist, prüft jede Segment-URL mit `ValidateMediaUri`, benennt Segmente nach ihrer Mediensequenz um und reicht sie mit .NET durch (eigene Slots, 10 s ohne Daten = Abbruch, bis zu drei Versuche mit 0,4 s und 1,5 s Pause; nach einem Abbruch mitten im Segment geht es per Range-Anfrage ab dem erreichten Byte weiter). Eine erste Fassung puffert jedes Segment ganz; im Test brauchten zwei Segmente je 8 s, Emby wartete 15 s auf die erste Ausgabe und brach mit 500 ab. Durchreichen ist auch schneller als vorher (Start meist 1–2 s statt 3–4 s). Scheitert ein Segment endgültig, steht das im Log; ffmpeg erhält 502. Ob es dann überspringt, entscheidet weiter ffmpeg. Fertige Listen (VOD) werden 10 Minuten wiederverwendet, Live-Listen jedes Mal neu gelesen. Werbung, Schlüssel oder DRM berührt das nicht: Es werden dieselben Segmente geladen, `EXT-X-KEY` bleibt ein Fehler.

Ergebnis (durchreichende Fassung): 60 von 60 Spul-Läufen auf 5:00 (je 30 auf 4.10.2 und 4.11.0.20) ohne Versatz (0,02 s), 0 Wiederholungen nötig, 0 „Failed to open segment“, kein 500 aus diesem Weg. Der Wiederholungs-Pfad selbst wurde im Test nie ausgelöst. Der .NET-TLS-Stack hatte das Problem also gar nicht; die Wiederholung ist nur noch Absicherung.

Verworfen:
- ffmpeg-Optionen wie `seg_max_retry`: Embys ffmpeg-Build kennt sie nicht (`-h demuxer=hls` zeigt nur `seg_format_options`).
- Neustart der Umrechnung nach einem übersprungenen Segment: erkennt den Fehler erst, wenn der Versatz schon ausgeliefert ist.
- Den ganzen Medienstrom über den Range-Proxy (wie beim adaptiven Weg): ändert den bewährten HLS-Weg mehr als nötig.

## 2026-11-29: Eigene Quellen mit getrennter Tonspur werden immer umgerechnet (2.1.0.3)

Nachtrag zum DRM-Ausweg darunter. Im Test auf Wegwerf-Emby 4.10.2 brach 2.1.0.2 beim Stalker-Trailer bei normaler Bitrate (h264, 8 Mbit) mit HTTP 500 ab: „Native YouTube audio/video input synchronization could not be verified.“ Ursache: Emby wollte das Video kopieren, und `YouTubeDirectSeekCompatibility.Apply` lehnt `copy` bei getrennter Tonspur bewusst ab (kopiertes Video startet beim Suchen am vorherigen Keyframe, der getrennte Ton exakt, das ergibt Versatz). Derselbe Fehler trifft auch normale YouTube-Trailer über den HLS-Master mit eigener Audiogruppe, schon seit 2.0.14.2: Kanalvideos setzen `AllowVideoStreamCopy=false` in PlaybackInfo, native Trailer laufen nicht über diese Erkennung.

Entscheidung: Ein Prefix an `EncodingHelpers.TryVideoStreamCopy` (4.10.2 `Emby.Server.MediaEncoding.Encoder`, 4.11.0.20 `Emby.MediaEncoding.Encoder`, gefunden über `FindType`) setzt für kanonische Direktquellen (`IsCanonicalDirectSource`, Besitz per `RequireOwnedMediaUri`/`RequireOwnedManifestPath`) mit externer Tonspur `BaseRequest.AllowVideoStreamCopy=false`. So macht es Emby selbst bei ForceTranscoding (`DemandsBuilder`). Das Ziel läuft durch `EmbyPatchSafety.RequirePatchable`; schlägt das Setzen fehl, bricht die Wiedergabe mit Meldung ab statt still zu kopieren. Der Guard in `Apply` bleibt unverändert.

Verworfen:
- Den Guard lockern und Copy erlauben: ergibt A/V-Versatz nach jedem Suchen.
- Muxed itag 18: nur 360p.
- Nur die Trailer-Erkennung in PlaybackInfo nachrüsten: greift nur, wenn der Client diesen Weg nimmt; die Kopierentscheidung selbst ist die eine Stelle, die jede Wiedergabe durchläuft.

Beleg (Wegwerf 4.10.2 und 4.11.0.20, Profil h264/aac 8 Mbit): Stalker-Trailer ab 0/57/100 s und Trailer dQw4w9WgXcQ ab 0/100 s laufen mit `libx264`, A/V-Abstand höchstens 0,02 s; Kanalvideos ab 0/300 s unverändert; ein lokaler Film wird weiter kopiert (`-c:v:0 copy`).

## 2026-11-29: DRM-geschützter HLS-Master weicht auf unverschlüsselte DASH-Formate aus

Löst die Regel im Code ab, nach der ein angebotener HLS-Master nie zu einem anderen Weg führen darf (Kommentar in `YouTubeChannel.DirectPlayback.cs`).

Anlass: Der Trailer `Xqyz6TS72TY` (Film „Stalker“) spielte am LG nicht. Sein HLS-Master enthält `#EXT-X-SESSION-KEY` mit FairPlay (`skd://`), die Audio-Renditionen sind verschlüsselt. `YouTubeDirectManifest.Select` wirft dabei absichtlich, die Quelle schlug mit „Direct source preparation failed at HLS master selection“ fehl. Die DASH-Formate desselben Videos (137 + 140) sind unverschlüsselt und dekodieren sauber (mit yt-dlp nachgestellt, Log am Heimserver 29.11.).

Entscheidung (Elias, 29.11.): Hat der Master Schlüsselangaben (`#EXT-X-SESSION-KEY` oder `#EXT-X-KEY`), nimmt `GetMediaSourcesAsync` den adaptiven Weg über `YouTubeAdaptiveSourceBudget`. Der Resolver übernimmt keine Formate mit `drmFamilies`. Entschlüsselt wird nichts; genutzt wird nur, was YouTube selbst unverschlüsselt ausliefert.

Warum die alte Regel sonst bleibt: Sie soll verhindern, dass ein kaputter oder verweigerter Master still durch eine schlechtere Quelle verdeckt wird. Ein DRM-Master ist weder kaputt noch verweigert, er ist auf diesem Weg grundsätzlich nicht abspielbar. Deshalb ist nur dieser Fall ausgenommen; ungültige Master und fehlende Qualität bleiben Fehler.

Verworfen:
- Trailer ohne baubare Quelle gar nicht als Extra anlegen. Kein Fehler mehr, aber am LG auch kein Trailer.
- Trailer-Item löschen. Der Trailer-Sync legt es neu an, das behandelt nur das Symptom.
- Verschlüsselte Renditionen irgendwie lesbar machen. Verstößt gegen die Projektregel, nichts zu umgehen.

Grenze: Ohne native Hooks (hookfreier Betrieb) braucht der adaptive Weg mit getrenntem Ton die Hooks, dort bleibt es beim Fehler.
