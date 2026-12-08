# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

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
