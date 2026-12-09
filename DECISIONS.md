# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

## 2026-12-09: RSS-Abgleich fest jede Minute für alle Feeds (2.1.0.9, löst „1 Minute mitwachsend“ ab)

Problem: Ab 30 Feeds wuchs die Runde auf zwei Sekunden je Feed. Bei 150 Abos hätte ein neues Video bis zu fünf Minuten gebraucht, bis es überhaupt bemerkt wird.

Entscheidung: Elias will das Intervall für alles auf eine Minute, also jeder Kanal- und Playlist-Feed einmal pro Minute, egal wie viele es sind. Die Abrufe verteilen sich gleichmäßig über 90 % der Minute, höchstens vier laufen gleichzeitig, damit auch langsame Antworten die Runde nicht verlängern. Die Auswertung und das Füllen bleiben der Reihe nach. 429 pausiert weiter 30 Minuten, private Playlists (dreimal 404) weiter einen Tag. Die Wiederholungen eines noch nicht sichtbaren Videos bleiben bei 2, 4, 8, 16 und 32 Minuten: Jede Füllung kostet 1 bis 2 Quota-Einheiten, im Minutentakt würde ein ausgeblendetes Short eine Stunde lang jede Minute Quota kosten.

Abgedeckt sind damit alle Ordner, für die YouTube einen Feed anbietet: Kanäle (Videos/Shorts/Live, auch per Uploads-Playlist `UU…`) und öffentliche Playlists (`PL`/`OL`), in der Kanal-Liste, geteilt, persönlich und im Google-Konto. Keinen Feed haben Suche, Trends, Kategorien, „Mag ich“, „Später ansehen“ und private Playlists. YouTube-Music-Ordner (`ytmpl`) bleiben ausgenommen: Sie sind kuratierte Katalog-Listen und laufen über einen eigenen Ladeweg, dessen Cache `InvalidateCacheContaining` nicht sicher trifft; ungetestet bleiben sie lieber beim Kanalscan.

Risiko: Bei vielen Feeds gehen mehrere Anfragen pro Sekunde von derselben IP an youtube.com, die im Direktmodus auch die Streams lädt. Eine Drosselung (429) pausiert den Abgleich, die Wiedergabe ist davon nicht belegt betroffen, aber nicht ausgeschlossen.

Verworfen:
- Zwei Sekunden je Feed ab 30 Feeds (vorheriger Stand): Elias will für alle Feeds eine Minute.
- Alle Feeds gleichzeitig zu Beginn der Minute: Lastspitze gegen youtube.com, wahrscheinlichere 429.
- Wiederholungen im Minutentakt: Quota-Verbrauch ohne Nutzen bei ausgeblendeten Shorts.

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

## 2026-12-09: Startmessung der Auto-Qualität ohne Verbindungsaufbau, größere Probe, Logzeile pro Start

Problem: Elias sah gelegentlich Starts in 480p, obwohl „Automatisch“ und 1080p eingestellt waren. Im Log stand dazu nichts.

Ursache: `YouTubeSourceBudget` misst nur beim Start und nach dem Spulen, mit höchstens 512 KiB. Die Zeit lief ab vor der Anfrage, Verbindungsaufbau, TLS und Wartezeit bis zum ersten Byte zählten also als langsame Übertragung. Bei 512 KiB macht das einen großen Teil der Messzeit aus. Belegt am Server (25.11. bis 09.12.): 24 Starts, 2 davon 480p, keiner mit Fallback-Zeile; ein zu niedriger Messwert erzeugte keine Logzeile. Stichprobe am 09.12.: 512 KiB in 0,84 s, davon 0,32 s bis zum ersten Byte, während nzbdav rund 395 Mbit/s zog. Die ausgelastete Leitung ist vermutlich der Hauptgrund, die Messmethode verstärkt ihn.

Entscheidung (Elias, 09.12.): HLS-Probe bis 2 MiB, Durchsatz ab dem ersten Datenblock (bei zu kurzer Probe der bisherige Gesamtwert, der höhere gilt). Der adaptive Weg holt erst 64 KiB ungemessen und misst dann bis zu 1 MiB auf derselben Verbindung. Fristen (1,8 s gesamt), 40 % Reserve und 90 s Gültigkeit bleiben. Jeder Start loggt gewählte Stufe, beste kompatible Stufe und Budget oder Fallback-Grund, jede Messung den Durchsatz.

Verworfen:
- Reserve von 40 % senken: macht echte Engpässe häufiger zu Rucklern, die Messmethode war das größere Problem.
- Während der Wiedergabe nachmessen und hochschalten: Der native HLS-Master hat nur eine Stufe, Emby müsste die Quelle neu starten. Großer Umbau mit Unterbrechung.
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
