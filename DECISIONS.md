# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

## 2026-12-23: Qualität nach Bildfläche statt nach Höhe, Leiter folgt Embys Ausgabegröße (2.1.1.8)

Problem: Ein Short lief höchstens in 480x854 und hieß „854p“. Grenze und Leiter verglichen die Höhe, und die nächste Stufe eines Hochkant-Videos hat 1280 Zeilen. Umgekehrt lud der Software-Weg immer die beste Stufe, auch wenn der Client 480p verlangte: Der Reviewer fand 1080p-Segmente für eine 852x480-Ausgabe.

Entscheidung:
- `YouTubeDirectQualityPolicy.Quality` rechnet Breite und Höhe in YouTubes „p“ um: die kurze Seite, mindestens aber die lange Seite mal 9/16. 1080x1920 und 1920x804 sind damit 1080p. Grenze, Leiter, Startbudget, Name und Log benutzen diesen Wert.
- Steht in Embys Filterkette schon eine Zielgröße, nimmt `YouTubeAdaptiveOutput` sie für die eigene Skalierung, und die Leiter endet bei der günstigsten Stufe, die diese Größe füllt. Vorher galt das nur beim GPU-Entpacken, und dort endete sie bei der nächstkleineren.
- Eine Stufe, die mehr kostet als eine bessere, fliegt aus der Leiter.
- Der Ton kommt aus der Gruppe der besten Stufe. Bei schwacher Startmessung blieb sonst die 48-kbit/s-Spur bis zum Ende, auch wenn das Bild auf 1080p stieg. Der Schlüssel einer Tonspur enthält die Gruppe nicht mehr, damit eine gemerkte Auswahl beim nächsten Start noch passt.

Außerdem:
- Ein Nutzer ohne das Recht „Videos konvertieren“ bekommt von PlaybackInfo jetzt `NotAllowed`. Emby gab ihm eine Adresse, deren erstes Segment mit HTTP 500 endete, weil Bild und Ton getrennte Eingänge sind und immer umgerechnet wird.
- Ein fremder Ordner im Manifest-Zwischenspeicher (Synology legt `@eaDir` an) beendet nicht mehr jede Wiedergabe.
- Lässt sich eine PlaybackInfo-Methode nicht patchen, bleiben Kapitel, Trailer und Untertitel trotzdem an. Mehr als zwei passende Codec-Methoden in einer künftigen Emby-Version schalten die direkte Wiedergabe nicht mehr ab, der Hook darauf ändert mehrfach aufgerufen nichts.

Belege (Nachbau, Emby 4.11.0.27): Short 1080x1920 wird gemeldet und für einen Web-Client mit 1080 Zeilen als 608x1080 aus der 720p-Stufe geliefert. Client mit 480p lädt nach dem ersten Segment nur noch 480p. Bei einer Leitung, die von 20 auf 2,2 und 1,1 Mbit/s fällt, geht es auf 360p und kurz auf 240p, mit 2.1.1.7 bis auf 144p für 23 Segmente.

Verworfen: Immer die beste Stufe laden und verkleinern. Das Bild ist etwas schärfer, kostet aber ein Mehrfaches an Leitung und Entpackzeit, und der GPU-Weg macht es seit 2.1.1.1 schon anders.

## 2026-12-23: Transport laufender Wiedergaben: ffmpeg bremst YouTube nicht mehr, Adressen werden erneuert, jeder Zuschauer regelt für sich (2.1.1.8)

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
Echte YouTube-Adressen und Elias' Server stehen noch aus.

Verworfen:
- Jedes Segment erst ganz laden und dann ausliefern: Das war schon am 29.11. zu langsam für Embys 15 s bis zur ersten Ausgabe.
- Die Frist nur verlängern: YouTube schließt eine Verbindung, von der lange niemand liest, und der Platz bleibt belegt.
- Adressen nach der Uhr erneuern: Das kostet Player-Aufrufe für jede Wiedergabe, auch wenn nie etwas abläuft, und hilft bei einer neuen IP nicht.
- Unbegrenzt wiederholen: Ein gelöschtes oder gesperrtes Video hielte ffmpeg und einen Platz fest.

## 2026-12-23: Sichtbarkeits-Hook bindet auch die WHERE-Methode von Emby 4.11.0.26 und 4.11.0.27 (2.1.1.8)

Problem: Auf der Beta 4.11.0.27 fehlen mit 2.1.1.7 alle Kanalordner, beim Admin und bei jedem Nutzer. Übrig bleiben nur Playlist-Ordner. Im Log steht „Personal catalog visibility unavailable; new personal folders are disabled“.

Ursache: Emby 4.11.0.26 hat an die interne Methode, die die WHERE-Bedingungen einer Abfrage baut, zwei optionale Schalter angehängt, 4.11.0.27 zwei weitere. Das Plugin suchte die Methode über die exakte Parameterliste und fand sie nicht mehr. Damit fielen alle vier Sichtbarkeits-Hooks aus.

Entscheidung: Fest sind nur noch die vier führenden Parameter. Dahinter dürfen beliebig viele `bool` oder `bool?` stehen, und es muss genau eine Methode passen. Die Strukturprüfungen in `FindTargets` (welche Methode ruft wen in welcher Reihenfolge auf) bleiben unverändert, sie sind weiter der eigentliche Beweis.

Belege: `FindTargets` liefert mit dem Fix auf 4.10.3.0, 4.11.0.20, .24, .26 und .27 je vier Bindungen, ohne den Fix auf .26 und .27 keine. Im Wegwerf-Emby 4.11.0.27 sehen Admin und Nutzer die Kanalordner wieder.

Verworfen:
- Eine Liste bekannter Parameterformen: Die nächste Beta mit einem weiteren Schalter bricht wieder.
- Die Methode nur über ihren Namen suchen: Ab 4.11.0.18 sind private Namen verschleiert.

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

Fix: Fehlt die Kette, setzt das Plugin `-filter_complex "[0:0]scale_vaapi@yt=w=W:h=H:format=nv12[yt_out0]"` ein, ersetzt `-map 0:0` durch `-map [yt_out0]` und gibt dem Encoder `-noautoscale`. Für QSV und CUDA geschieht dasselbe mit `scale_qsv` und `scale_cuda`, ohne Test auf echter Hardware. Weiter abgelehnt bleibt ein Befehl mit `-vf`/`-filter:v` oder mit mehreren `-map 0:0`.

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
  - Mit GPU-Entpacken (`-hwaccel qsv|cuda` und gleichem Ausgabeformat) bekommt der erste `scale_qsv`/`vpp_qsv`/`scale_cuda` die Größe, dazu `-noautoscale`. Die Option `w/h` gibt es in Embys ffmpeg 5.1 und 8.0 für alle drei Filter (`ffmpeg -h filter=…`).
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
- Persönliche Ordner: Harmony kann in .24 keine einzige Methode des verschleierten LibraryManager kopieren („Unexpected null … DMD<…>“, auch bei `GetItemList`, `GetStudios` usw.; der Typname enthält `,`, `+` und `\`). Auf .22 und 4.10 klappt der Patch auf `SetUserAndParents`. Repository, View- und DTO-Dienst lassen sich in .24 patchen.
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
