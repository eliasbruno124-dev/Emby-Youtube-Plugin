# Orientierung im Plugin

Diese Seite erklärt die Architektur; [CODE_MAP.md](CODE_MAP.md) enthält die automatisch ermittelten Dateien und Deklarationen. Vor einer Änderung: `node tools/code-map.mjs check`. Ein Fehler bedeutet, dass Karte oder fachlicher Prüfstand nicht mehr zum Quellcode passen. Die [Wartungsanleitung](CODE_MAP_MAINTENANCE.md) beschreibt die getrennte Neuerzeugung und fachliche Prüfung.

Die Karte beschreibt den Repository-Quellcode. Sie beweist weder, dass eine bestimmte Emby-Version einen privaten Reflection-Einstieg besitzt, noch dass ein nativer Client einen gesendeten Befehl tatsächlich sichtbar umsetzt.

## Die wichtigsten Einstiege

| Aufgabe | Einstieg | Wesentliche Verbindung |
|---|---|---|
| Plugin registrieren, Einstellungen speichern | [Plugin.cs](../Plugin.cs): `Plugin`, `GetPages`, `SaveConfiguration` | Konfiguration, Webressourcen, Cache und Refresh |
| Früher Datenschutzschutz | [YouTubePersonalStartup.cs](../YouTubePersonalStartup.cs): `Run` | Native Guards vor Embys HTTP-Freigabe; keine Refresh-/Home-Jobs |
| Start/Ende und Hintergrundarbeit | [PluginEntryPoint.cs](../PluginEntryPoint.cs): `Run`, `Dispose` | Emby-Dienste, Ereignisse, Polling, Resume, Reparaturen |
| Update-Hinweis und Plugin-Update | [YouTubePluginUpdater.cs](../YouTubePluginUpdater.cs): `RefreshAsync`, `InstallAsync` | GitHub-Release, Aktivitätsprotokoll, Plugin-Datei, ausstehender Neustart |
| Ordner und Videos liefern | [YouTubeChannel.cs](../YouTubeChannel.cs): `GetChannelItems` | Partielle Dateien für Ordner, Metadaten und dynamische Wiedergabe |
| YouTube-Daten abrufen | [YouTubeApi.cs](../YouTubeApi.cs): Endpoint-Methoden, `TryGetCachedJsonAsync`, `GetJsonAsync` | Cache, gemeinsame laufende Requests, Quota, Transport |
| Wiedergabe vorbereiten | [PlaybackIntentInterceptor.cs](../PlaybackIntentInterceptor.cs): `Install`, `CapturePlaybackInfo`, `NormalizeYouTubeMediaSources` | GET/POST PlaybackInfo und explizite Startabsicht |
| Native YouTube-Wiedergabe | [YouTubeChannel.DirectPlayback.cs](../YouTubeChannel.DirectPlayback.cs): `GetChannelItemMediaInfo`, `GetMediaSourcesAsync` | Verwaltete Medienauflösung, Emby-Transcoding und externe Untertitel |
| Film-/Serientrailer nativ | [YouTubeTrailers.cs](../YouTubeTrailers.cs): `Ensure`, `YouTubeTrailerMediaSourceProvider` | LocalTrailers-Endpunkt, DTO-Zähler, pfadlose Trailer-Extras |
| Client-Wiedergabe anpassen | [DashboardYouTubePlayerInterceptor.cs](../DashboardYouTubePlayerInterceptor.cs): `PatchResource` | Externe Emby-JavaScript-Bundles und [YouTubeEmbed.html](../YouTubeEmbed.html) |

Emby findet Provider und Services über deren Schnittstellen beziehungsweise Route-Attribute. Diese Einstiege müssen nicht von einer anderen Pluginmethode direkt aufgerufen werden. Harmony-Hooks und Reflection sind ebenfalls bewusst manuell dokumentierte Verbindungen, keine automatisch bewiesenen Aufrufkanten.

## Einstellungen → sichtbare Inhalte

Die [Konfigurations-HTML](../Configuration/YouTubeConfiguration.html) bindet den [AMD-Controller](../Configuration/YouTubeConfiguration.js). Dieser lädt Werte und speichert von selbst: Checkboxen und Auswahlfelder sofort, Text und Zahlen beim Verlassen des Feldes oder mit Enter. Er schickt nur geänderte Felder und reiht Änderungen während einer laufenden Speicherung in eine weitere ein; beim Verlassen der Seite geht eine offene Änderung noch hinaus. `YouTubeConfigSaveService.Post` liest den Request asynchron, prüft alle Werte vor dem ersten Schreiben und ändert nur die gelieferten Felder unter einer gemeinsamen Sperre. Zu den beiden Listen schickt die Seite auch ihren Ausgangsstand (`SavedItemsBase`, `WatchLaterPlaylistBase`); der Server übernimmt daraus nur, was hinzugekommen oder entfernt worden ist. `Plugin.SaveConfiguration` normalisiert und persistiert sie.

`ComputeConfigHash` in `PluginEntryPoint` entscheidet, ob Inhalte neu geladen werden müssen. Derselbe Vertrag beeinflusst `YouTubeChannel.DataVersion`. Ein neues inhaltsrelevantes Feld benötigt deshalb nicht nur ein Formularfeld: auch DTO, Konfiguration, Normalisierung und Hash/Invalidierung müssen geprüft werden. Das bloße Ändern des Pollingintervalls darf nicht unnötig YouTube-Daten neu abrufen.

`ChannelRefreshInvoker` in `PluginEntryPoint.cs` serialisiert Refresh-Anforderungen und sammelt nötige Folgedurchläufe. Seine Aktivitätsmarkierung bleibt bis zum tatsächlichen Ende des Emby-Refreshs bestehen. Sortier- und Bildreparaturen berücksichtigen diese Markierung, damit ihre Datenbank-Schreibvorgänge nicht mit einem laufenden Scan kollidieren.

## Persönliche Schlüssel und Kanäle

`Plugin.GetPages` registriert das persönliche HTML mit `EnableInUserMenu=true`
und `IsMainConfigPage=true`. Im geprüften Emby Web 4.10.2.0 führt der Weg über
Avatar → App-Einstellungen → My YouTube. Die Menüliste fordert
`PageType=PluginConfiguration`; Embys `ConfigurationPageInfo` klassifiziert HTML
mit `IsMainConfigPage=false` dagegen als `None`, sodass der Seitenfilter es
entfernt. Die Plugin-Karte fragt `EnableInUserMenu=false` ab und behält dadurch
`YouTubeConfiguration` als Admin-Einstellungsseite, unabhängig von der
Sortierung. Der separate JavaScript-Eintrag ist wegen seiner Dateiendung kein
Konfigurations-Menüeintrag. Diese Klassifikation gewährt keine Adminrechte;
persönliche Daten bleiben durch den authentifizierten MySettings-Dienst
benutzergebunden. Der Abgleich mit den tatsächlichen Server-/Clientfunktionen
ersetzt keinen echten Nichtadmin-HTTP- oder Browser-Praxistest.

`EnablePersonalApiKeys` und `EnablePersonalSubscriptions` sind unabhängige,
standardmäßig ausgeschaltete Administratoreinstellungen. `PersonalChannelVisibility`
bestimmt, ob hinzugefügte Kanäle nur im eigenen Bereich oder zusätzlich im
gemeinsamen Katalog erscheinen. [YouTubePersonalService](../YouTubePersonalService.cs)
leitet den Besitzer ausschließlich aus der authentifizierten Emby-Identität ab;
Teiländerungen benötigen die aktuelle Revision. Ein API-Diensttoken ohne Benutzer
darf diese Oberfläche nicht verwenden. Die [persönliche Seite](../Configuration/YouTubePersonal.js)
benutzt keine globale Konfiguration und zeigt gespeicherte Schlüssel niemals an.

[YouTubePersonalProfiles](../YouTubePersonalProfiles.cs) hält begrenzte, verschlüsselte
Profile unter `youtube-personal` im Emby-Datenverzeichnis. Dateirechte und atomare
Ersetzung schützen die Ablage; der daneben liegende Schlüssel ist kein Schutz
gegen den Serveradministrator. Abschalten bewahrt die Werte, deaktiviert aber
Verwendung und Änderungen. Beschädigte oder fremde Ablagen werden nicht überschrieben.

[YouTubeChannel.Personal](../YouTubeChannel.Personal.cs) erstellt in `OwnUser`
flache persönliche Kanalwurzeln neben den gemeinsamen Kanälen. Ordner-IDs tragen
Profil-Scope, Modusmarker und einen Hash des konkreten Abobeitrags; derselbe Marker
bleibt auf Ordnernachkommen erhalten. Aktueller Modus, Abo-Freigabe und aktuelle
Beitragsliste entscheiden auch über bereits materialisierte Einträge. Alte
`My YouTube`-Wurzeln sind in `OwnUser` gesperrt; alte flache Wurzeln sind in `Shared`
auch bei aktiviertem persönlichem Schlüssel gesperrt. In `Shared` gibt es den
persönlichen `My YouTube`-Ordner nur mit aktiviertem vorhandenem eigenem Schlüssel.
Die gemeinsame
Kanalvereinigung verwendet weiterhin alle aktiven Beitragsprofile. Dieselbe
Ordnerberechtigung gilt für neue Wurzeln, alte materialisierte Einträge,
Ordnerabrufe und die Gültigkeit laufender persönlicher Arbeit. Eine geänderte
Kanal-Datenrevision verwirft alte Emby-Ordnerlisten auch bei unveränderter
Pluginversion; Konfigurationshash und Katalogrevision invalidieren weiterhin
Umstellungen und Profiländerungen. Die Einstellungsseite bleibt unverändert.
Ordner-IDs erhalten den Scope des Profils, Video-IDs und Kanalabstammung bleiben für die native Wiedergabe erhalten.
Ein eingeschalteter vorhandener eigener API-Schlüssel gilt für eigene Kanäle; ohne eigenen Schlüssel gilt der globale Schlüssel. Ein ungültiger
eigener Schlüssel wird nicht heimlich durch den globalen ersetzt. Gemeinsame Kanäle und die zusätzlichen `Shared`-Beiträge verwenden den globalen
Schlüssel. Identische gemeinsame Kanalwurzeln werden nicht nochmals als eigene
Wurzel eingefügt. Das Umhängen erzeugt neue native Item-IDs: alte Deeplinks und
benutzerbezogene Itemdaten werden nicht automatisch migriert.
Die persönlichen Profile und Schlüssel bleiben trotzdem getrennt. Das sind
lokal verwaltete Kanäle, keine OAuth-Synchronisierung mit Google-Abos. Die
optionale Google-Anmeldung ist davon getrennt: [YouTubeGoogleAuth](../YouTubeGoogleAuth.cs)
führt den OAuth-Gerätefluss (`youtube.readonly`) und erneuert Zugriffstoken nur im
Speicher; das Refresh-Token liegt im selben verschlüsselten Profilspeicher
(`SetGoogleAccount`). [YouTubeChannel.Account](../YouTubeChannel.Account.cs) baut
den Ordner „My YouTube account“ mit IDs `personal_x_<scope>_acct_…`. Ein Abo ist
dort die Upload-Playlist (`playlist_x_UU…`) statt der Kanalaufteilung in Videos/Shorts/Live:
Emby füllt Kanalordner nur beim Einlesen bis `ContentRefreshDepth` (4 Ebenen), nie beim
Öffnen, und die Aufteilung läge auf Ebene 5. `MayView`
gibt sie unabhängig von `PersonalChannelVisibility` nur dem Besitzer frei.
Anfragen darin laufen in einem `YouTubePersonalRequestContext` mit `BearerToken`;
`GetJsonAsync` sendet dann `Authorization: Bearer` statt des API-Schlüssels, und
wie bei allen persönlichen Kontexten gibt es keinen Plattencache.

[YouTubePersonalVisibility](../YouTubePersonalVisibility.cs) ergänzt Embys native
benutzerbezogene Abfragen, promovierte Kanalwurzeln und Item-DTOs. SQL-Ausschlüsse
greifen vor Zählung und Seiteneinteilung. Berechtigungen werden nicht zwischengespeichert.
Die DTO-/View-Hooks laufen global, schränken aber ausschließlich nachgewiesene
YouTube-Kanalitems ein. Elternlose Personen, Genres, Studios und andere fremde
Items passieren unverändert; fehlende oder zyklische fremde Ahnen allein sind
kein Sperrgrund. Nur ein Providerpräfix am Item oder einem beobachteten Ahnen
sperrt eine ungeklärte Kette. Eine vollständig bekannte fremde Folder-/Kanalwurzel
hat Vorrang vor zufällig gleichen Präfixen; dieser Vorrang gilt nur bei bekannter
Kanal-ID. Die Hooks lesen die Kanal-ID ausschließlich aus einem Cache: sie laufen
innerhalb von Embys eigenen Abfragen, die bereits eine Datenbankverbindung halten,
und ein eigener Lookup dort holte eine zweite Verbindung, was mit wartendem
Schreiber alle Bibliotheksanfragen dauerhaft blockierte (frische Installation).
Aus demselben Grund liest der View-Hook die Elternkette über den `IDataContext`
von `GetUserViews` (`GetItemById(id, IDataContext)`) statt über eine zweite Verbindung; die DTO-Hooks
haben keinen Kontext und nutzen weiter `GetItemById` (im Speicherabzug vom
29.11.2026 nicht unter den wartenden Threads).
Emby 4.11.0.24 lässt keine Methode seines verschleierten LibraryManager patchen.
Dann sitzt der SQL-Ausschluss als Prefix auf dem WHERE-Builder des Repositorys und
liest dort nichts: Er nutzt eine Momentaufnahme der Kanalordner samt Ausschlusslisten
bekannter Nutzer, die ein Timer alle 15 s außerhalb jeder Abfrage berechnet. Zwischen zwei Aufnahmen kann ein neuer oder
entzogener Ordner im SQL-Filter fehlen; View- und DTO-Hooks prüfen weiter ungecacht.
Aufgelöst wird die ID beim Start und, solange der Kanal noch fehlt, durch einen
Hintergrund-Poll; bis dahin bleiben Items mit Providerpräfix gesperrt. Unmarkierte verwaiste Raw-Items sind
ohne Herkunftsnachweis nicht als YouTube-Inhalt klassifizierbar und passieren.
DTO-Kopien samt Zurücksetzen von Counts/UserDataSet entstehen nur bei positiv
verifizierter YouTube-Kanalzugehörigkeit; fremde Iteminstanzen bleiben identisch.
Alte unmarkierte `channel_x_`-Wurzeln werden ebenfalls geprüft; eine negative
Anfangsprüfung überspringt spätere Prüfungen nicht. [YouTubeChannelProvenance](../YouTubeChannelProvenance.cs)
markiert neue gemeinsame Beiträge samt Ordnernachkommen mit `personalshared_x_`.
Ihre Berechtigung hängt vom aktuellen Modus und aktuellen aktiven Abos ab.
Unmarkierte Admin-Altrows brauchen einen aktuellen expliziten UC-Eintrag oder
eine paarweise bestätigte Handle→UC-Zuordnung aus [YouTubeAdminProvenance](../YouTubeAdminProvenance.cs).
Die atomare JSON-Datei im Plugin-Datenverzeichnis enthält nur Schema,
normalisierte Handles, kanonische UC-IDs und einen Fingerprint der Admin-Kanalbegriffe.
Schlüssel, Profile und eine bloße Root-ID-Vereinigung werden nicht gespeichert.
Der Fingerprint ignoriert Keys und persönlichen Sichtbarkeitsmodus, wird aber bei
jeder Freigabe gegen aktuelle Admin-SavedItems geprüft. Änderungen dieser
Kanalbegriffe entwerten die alte Bindung. Eine neue positive Zuordnung ersetzt
die alte UC-ID desselben Handles. Offline gilt der letzte positive Nachweis.
Der frühe EntryPoint lädt diese Datei nach dem Katalog-Reset und vor HTTP-Freigabe.
Fehlende Handles werden unabhängig vom Emby-Providercache cache-first mit dem
Serverkey aufgelöst; insgesamt höchstens 30 Sekunden warten, maximal 128 fehlende
Handles pro Start. Nur positive kanonische Antworten dürfen die Map ergänzen.
Teilweise, fehlende oder korrupte Nachweise gelten nicht als vollständig;
unbelegte Einträge bleiben gesperrt. Ohne Erstnachweis, brauchbaren Cache oder API-Antwort ist eine
sofortige Wiederherstellung nicht beweisbar. Nicht-Admin-Altrows bleiben separat
an aktuelle Shared-Provenienz gebunden; ohne erfolgreichen Refresh gibt es dafür
keine feste obere Freigabefrist. Der globale Admin-Builder aktualisiert die Map,
persönliche/Shared-Lookups dürfen das nicht.
Snapshot, Konfigurationshash und Katalogrevision sperren veraltete Publikationen;
persönliche Aufrufe dürfen den globalen Herkunftsnachweis nicht befüllen.
Der separate frühe EntryPoint installiert diese Guards vor der HTTP-Freigabe.
DTO-Aufrufe erhalten eine lokale flache Kopie ohne vorbefüllte Child-/Recursive-
Counts, damit native Benutzerabfragen die Zählung mit denselben SQL-Ausschlüssen
neu berechnen; das geteilte Item wird nicht verändert.
Ohne vollständige geprüfte Laufzeitbindung werden
keine neuen persönlichen Ordner erzeugt. Exakte verbleibende DTO-/View-Bindungen
sperren bestehende persönliche Einträge bei einem unvollständigen Query-Vertrag.
Eine völlig veränderte künftige Emby-Laufzeit ist keine garantierte Datenschutzgrenze;
dieser Adapter muss nach Serverupdates überprüft werden. Administratorzugriff,
öffentliche YouTube-Videos und vom Client bereits gespeicherte Daten werden nicht
zu geschützten Medien umdefiniert.

[YouTubePersonalRequestContext](../YouTubePersonalRequestContext.cs) bindet
Metadatenarbeit an Besitzer, Revision und Schlüssel. Änderungen am Profil,
gemeinsamen Katalog oder an der Konfiguration verwerfen verspätete Ergebnisse.
Persönliche Aufrufe nutzen getrennte gehashte Memory-/In-flight-Schlüssel, keinen
Disk-Cache und keinen veralteten Disk-Fallback. Die globale Quota zählt nur
Versuche mit dem globalen Schlüssel. Echte HTTP-Anfragen übertragen den API-Key
im Header, nicht in ihrer URL; Redirects sind für diese API-Anfragen deaktiviert.

## Materialisierte Root-Struktur und Migration

Eine neue `DataVersion` oder eine geänderte Sichtbarkeitsregel startet für sich
keinen Scan. Der installierte Emby-Task `Refresh Internet Channels` fragt den
Provider-Root direkt ab; sein Standardtrigger ist ein 24-Stunden-Intervall.
Er ist der manuelle Weg für bereits vorhandene alte Materialisierungen.

[YouTubeRootMigration](../YouTubeRootMigration.cs) startet im normalen
`PluginEntryPoint.Run` nach der frühen Datenschutz-/Admin-Initialisierung.
Konfigurationsspeicherung, Hashpoll, Profiländerung und Benutzerberechtigung
melden Revisionen synchron an denselben Worker. Die älteren Upgrade-/Surface-
Benachrichtigungen nutzen ihn ebenfalls; Playlist-Inhaltsrefreshes bleiben normal.
Bei einem Sichtbarkeitswechsel wartet der Admin-Speicherendpunkt außerhalb seiner
Locks auf den Worker und einen frischen aktuellen Stempelnachweis. Erst danach
bestätigt er Erfolg; bei fehlendem Nachweis bleiben die Einstellungen gespeichert,
aber der Endpunkt meldet einen Fehler statt einen fertigen Layoutwechsel.
[YouTubeRootMaterialization](../YouTubeRootMaterialization.cs) fasst wiederholte
Meldungen zusammen. Pro angenommener Generation gibt es einen Versuch; ändert
sich die Admin-Identitätsrevision während des Scans selbst, ist höchstens ein
interner Abgleich je externer Meldung erlaubt. Instabile Daten ergeben keinen
endlosen Wiederholungszyklus. Neue echte Revisionen dürfen neue Arbeit auslösen.

Der stabile Revisionshash enthält Formatmarker, Channel-Datenrevision,
Inhaltskonfigurationshash, bestätigte Admin-Zuordnungen und aktive Profil-Scopes/
Revisionen/Beitragstokens. Die prozesslokale Katalogrevision gehört nur zur
laufenden Epoche. Der Stempel `youtube-root-materialization-v1.json` enthält
explizites Schema 1, Revisionshash und Fingerprint der Provider-Root-IDs; weder
Keys noch Profile oder Kanalnamen werden darin gespeichert. Ein passender
Stempel genügt nur zusammen mit einem frischen gleichen nativen Root-Fingerprint.
Ein neuer Nachweis ist auch bei unveränderter Assemblyversion erforderlich.
Nur bei nachweislich fehlender Stempeldatei kann eine bereits exakt passende
OwnUser-Struktur ohne Refresh übernommen werden: alle gemeinsamen IDs müssen
konfiguriert und kanonisch belegt sein, persönliche IDs zu aktuellem Scope und
Beitragstoken passen. Fehlende, zusätzliche oder mehrdeutige IDs verhindern das.
Zwei frische Root-Lesungen und unveränderte Epoche sichern diese Übernahme ab.
Ein vorhandener alter oder korrupter Stempel durchläuft dagegen den Refreshpfad.

Der Provider erfasst seine Epoche vor dem globalen Rootaufbau und meldet danach
dessen tatsächliche erwartete IDs. Persönliche Unterenumerationen, `msg`-Roots,
falsche Modus-Wrapper und unaufgelöste `channel_x_@handle`-Platzhalter sind kein
Nachweis. Der globale Admin-Builder darf einen positiv belegten kanonischen
Admin-Handle-Fallback nutzen; fehlt auch dieser, wird die gezielte Ausnahme bis
zum nativen Aufrufer durchgereicht. Ein Fehler-Ordner als Ersatzliste würde sonst
gute bestehende Roots löschen. Persönliche Schlüssel werden dabei nicht ersetzt.

Der Strict-Invoker fordert `RefreshChannelContent` für die registrierte
YouTube-Instanz mit aktueller Content-Tiefe und null Top-Level-Restriktion an.
Er teilt das Gate mit den normalen Refreshpfaden und wartet auf das echte Taskende;
Emby serialisiert zusätzlich intern pro Kanal. Aktivitätszähler bleiben bis zum
jeweiligen wirklichen Ende erhalten, auch über das alte 120-Sekunden-Tracking
hinaus und bei Cancellation. Ein älterer Abschluss darf keinen jüngeren Scan
als inaktiv markieren.

Erst nach dem echten Ende liest die Migration userlos alle direkten nativen
YouTube-Root-Rows mit explizit geladener `ExternalId`, ohne PresentationGrouping.
Leere ExternalIds sind keine Provider-Rows und werden entsprechend Embys
Retirement-Regel nicht mitverglichen. Alle übrigen IDs müssen exakt zum aktuellen
beobachteten Provider-Ergebnis passen, bevor der Stempel atomar geschrieben wird.
Cancellation und Revision werden erneut geprüft. Wegen nativer abgefangener
Unterordnerfehler belegt der Stempel nur die Root-Struktur, nicht jede tiefe
Videoliste oder einen fehlerfreien Netzwerkabruf. Bei Fehlern bleibt der Stempel
aus; dieselbe Generation wiederholt nicht automatisch. Die Datenschutzfilter
wirken während der ganzen Migration weiter, alte private IDs werden nicht geöffnet.

## Gemeinsame Ordner und Medien

[YouTubeMusicGenres](../YouTubeMusicGenres.cs) baut bei `ShowMusicGenres` (Standard aus) die Seite „Stimmungen & Genres“ von YouTube Music nach: Music (`musicgenres_x_root`, eigener Ordner oder vor den Trending-Videos der Kategorie Music) → Gruppen (`ytmgroup_x_<index>`) → Kategorien (`ytmcat_x_<params>`) → Abschnitte wie in der App (`ytmsec_x_<params>.<schlüssel>`, Schlüssel = Hash des Titels) → Playlists und Alben (`ytmpl_x_<playlist-id>`, Alben als `OLAK5uy_`-Playlist). Song- und Musikvideo-Abschnitte enthalten ihre Videos direkt (als playlistItems-förmiges JSON durch den normalen Playlist-Pfad). Die Struktur liest [YouTubeMusicCatalog](../YouTubeMusicCatalog.cs) über YouTube Musics Web-API (InnerTube `browse`, Client `WEB_REMIX`, ohne Schlüssel und Kontingent); Sprache und Land folgen `TrendingRegion`. Gespeichert werden nur extrahierte Modelle unter `<Cache>/youtube-music/` (Kategorienliste 7 Tage, Kategorieseite 1 Tag, bei Fehlern der letzte Stand bis 30 Tage). Hat eine neu geladene Seite weniger als halb so viele Kategorien, Abschnitte oder Einträge wie die gespeicherte (oder weniger Gruppen), gilt sie als halb verstandenes Layout: die gespeicherte bleibt, neuer Versuch nach 6 Stunden. Ist YouTube Music nicht lesbar, wirft der Ordner `UnavailableException` (wie `ChannelIdentityUnavailableException`), damit Emby die gespeicherten Ordner behält. Weil Embys Kanalscan alle Ordner bis acht Ebenen füllt und YouTube Music rund 3.000 Playlists und 1.250 Alben zeigt, liefert ein Playlist-Ordner nur Videos, wenn er „gewünscht“ ist: [YouTubeMusicBrowse](../YouTubeMusicBrowse.cs) hängt einen Harmony-Prefix an `Folder.GetItemsInternal` (Emby ruft den Kanal beim Browsen nie auf), erkennt das Öffnen eines Playlist- oder Abschnittsordners durch einen Benutzer (`User` gesetzt, `Limit != 0`; Kachelzählungen nutzen `Limit = 0`), merkt die Playlist 30 Tage bzw. die ersten 12 des Abschnitts 3 Tage vor (höchstens 300, Vorgeladene werden zuerst verdrängt; `youtube-music-opened.json` im Emby-Datenordner, weil der Plugin-Cache bei jedem Versionswechsel gelöscht wird und eine leere Liste alle gefüllten Playlists leeren würde) Das sofortige Speichern hängt an `ItemsService.Get(GetItems)` (GET `/Items?ParentId=`), also vor Embys Lese-Transaktion: Eine offene Lese-Transaktion hält Schreibzugriffe bis zum Ende der Anfrage auf (gemessen: Füllung wartete genau die 20 s Wartezeit des Prefix ab). Ist `ItemsService` geschützt (Emby 4.11.0.18), hängt derselbe Ablauf an `BaseApiService.GetUserForRequest(AuthorizationInfo, string, bool)` (unsere Prüfung: Instanz ist `ItemsService`, `ParentId`/`Limit` aus `Request.QueryString`), das der Handler ebenfalls vor der Transaktion aufruft. Der Prefix an `Folder.GetItemsInternal` füllt nur noch im Hintergrund und greift selbst nie auf die Datenbank zu: Der Aufrufer hält dort eine Leseverbindung aus Embys Pool, und ein Schreiber nimmt vor dem Schreiben alle Leseverbindungen (`PooledDatabaseConnectionManager.WaitForWriteAccess`); ein zweiter Lesezugriff aus diesem Thread würde mit einem wartenden Schreiber die ganze Datenbank blockieren. Hat ein geöffneter Playlist-Ordner noch keine Videos, speichert der Items-Prefix sie sofort (`ChannelRefreshInvoker.FillFolderDirectAsync`: Embys privates `ChannelManager.GetChannelItemsInternal`, per Signatur gefunden, ohne auf einen laufenden Kanalscan zu warten; Rückfall `RefreshFolderAsync` = `RefreshChannelContent` mit `restrictTopLevelFolderId`) und wartet bis 20 s; danach liest Emby den Ordner normal. Abschnitte füllen ihre ersten 12 Playlists im Hintergrund, eine nach der anderen. Während das Plugin eine Playlist selbst speichert, überspringt ein Kanalscan sie (`FillingElsewhere`, `UnavailableException`); Doppelte aus einem Rennen räumt `RemoveDuplicates` weg. Playlists ohne abspielbares Video oder mit API-Fehler werden 6 Stunden nicht erneut geladen (bei API-Fehlern behält Emby den gespeicherten Stand). Abschnitte und Playlists schreiben keine Zeile „GetChannelItems called“ (rund 6.000 je Scan). Musikordner proben keine Shorts und halten Playlist-Inhalte und Videodetails einen Tag (`MusicListTtlMs`), weil der Kanalscan alle 15 Minuten laufen kann. Personal-Kataloge zeigen die Musikordner nicht (`ShowMusicGenres` wird dort nicht übernommen). Suchtitel aus `search.list` kommen HTML-kodiert und werden in `ExtractVideos` dekodiert.

Kanalvideos sind in der Bibliothek Episoden (Serienname = YouTube-Kanal). Videos eigener Abos (OwnUser) tragen keinen Studio-Namen: Emby macht daraus einen bibliotheksweiten Studio-Eintrag, den kein Ordnerschutz erfasst. `YouTubePersonalVisibility.RepairPersonalStudios` leert beim Start im Hintergrund die von älteren Builds gespeicherten Studios unter persönlichen Ordnern und löscht danach unbenutzte Studio-Einträge gleichen Namens, weil Embys Kanal-Refresh eine gespeicherte Liste nie leert. [YouTubeVideoPresentation](../YouTubeVideoPresentation.cs) meldet sie in den Item-Daten an die Apps als `Video`: Mit der Benutzereinstellung „Spoiler bei ungesehenen Episoden ausblenden“ ignoriert Emby Web (4.11 `imagehelper.getImageUrl`) sonst das Primärbild jeder ungesehenen Episode und fragt es gar nicht erst an, die Karte bleibt leer. Gespeicherter Typ, IDs, Gesehen-Status, Fortsetzen und serverseitige Abfragen (z. B. Startseitenzeilen mit `IncludeItemTypes=Episode`) bleiben unverändert. Erkennung wie in der Bilddiagnose über Watch-Pfad und gespeicherten Episode-Typ, weil Listenabfragen keine Provider-IDs laden. Schalter `PresentVideosAsVideos` (Standard an, Einstellungsseite „Show YouTube videos as videos“): aus stellt die Episoden-Darstellung wieder her; folgenlos für Cache und Root-Materialisierung (nicht im Konfigurations-Hash). Folgen der Video-Darstellung in Emby Web: Datum nur als Jahr, Autoplay im Ordner folgt den Video- statt Episodenregeln, Webhooks melden `Video`.

| Partial-Datei | Zuständigkeit |
|---|---|
| [YouTubeChannel.State.cs](../YouTubeChannel.State.cs) | Geteilte Caches/Datentypen, ID-Prüfung, `_x_`, `LIVE_`, `REEL_` |
| [YouTubeChannel.Folders.cs](../YouTubeChannel.Folders.cs) | Root, gespeicherte Kanäle/Playlists/Suchen, Unterordner und Kategorien |
| [YouTubeChannel.MediaFolders.cs](../YouTubeChannel.MediaFolders.cs) | Pagination, Deduplizierung, Live-Kandidaten, Filter und Inhaltsflags |
| [YouTubeChannel.Mapping.cs](../YouTubeChannel.Mapping.cs) | API-Datensätze in `ChannelItemInfo`/`MediaSourceInfo` umwandeln |
| [YouTubeChannel.Enrichment.cs](../YouTubeChannel.Enrichment.cs) | Detaildaten, Verfügbarkeit, Region, Statistik, Laufzeit und Klassifikation |
| [YouTubeChannel.Aggregates.cs](../YouTubeChannel.Aggregates.cs) | Trending/Kategorie-Aggregate und nachträglicher Shorts-Filter |
| [YouTubeChannel.Shorts.cs](../YouTubeChannel.Shorts.cs) | Shorts-URL-/Seitenprüfung, Cache, Überlastungsschutz und begrenzter HTTP-Abruf ohne Hilfsprogramme |
| [YouTubeChannel.Live.cs](../YouTubeChannel.Live.cs) | LIVE-/UPCOMING-Kandidaten aus der Streams-Seite |

Normale Medienseiten werden vollständig dedupliziert und angereichert, bevor Filter und die gewünschte Ergebnisgrenze greifen. Sonst könnten früh verworfene Shorts/private Videos gültige spätere Seiteneinträge verdrängen. Trending und Live verwenden zusätzliche eigene Wege. Ein fehlgeschlagener Probe-Abruf ist nicht dasselbe wie eine erfolgreich gelesene leere Seite.

`MakeMediaSources` hält den Watch-Link als stabile Item-/Provider-Identität. Im alten Wiedergabemodus ist er zugleich die Quelle des YouTube-Players. Bei eingeschaltetem Direktmodus ersetzt `IRequiresMediaInfoCallback.GetChannelItemMediaInfo` diese Quelle vor der Wiedergabe durch echte Medien. Der persistierte Watch-Link ist dann ausdrücklich nicht direkt abspielbar; ein fehlgeschlagener Resolver darf nicht auf iframe oder YouTube-App zurückfallen.

## Direktmodus: Medienauflösung, Qualität und Untertitel

[YouTubeStreamResolver](../YouTubeStreamResolver.cs) verwaltet Auflösungen für validierte elfstellige Video-IDs innerhalb des Emby-Prozesses. Zwei aktive Auflösungen, zehn Gesamtaufträge, gemeinsam genutzte laufende Anfragen, Abbruch, kurze Fehlerpausen und der begrenzte Kurzzeitcache bleiben seine Zuständigkeit. [YouTubeManagedResolver](../YouTubeManagedResolver.cs) wandelt einen begrenzten Player-Snapshot in das private Medienformat um; einzelne Formate verursachen keine eigenen Verfügbarkeits-Probes. [YouTubeManagedHttp](../YouTubeManagedHttp.cs) begrenzt erlaubte Endpunkte, Methoden, Antwortgrößen, Anfragezahl und Fristen. Fehler enthalten keine signierten URLs oder ungefilterten Antworttexte.

Die einzige Installationsdatei ist die DLL. Der fest versionierte MIT-Quelltext unter [ManagedResolver](../ManagedResolver/) wird direkt mitkompiliert; es handelt sich um einen eingeschränkten Quelltext-Teilumfang, nicht um das unveränderte offizielle Binärpaket. Herkunft und lokale Anpassungen sind dort separat dokumentiert, die Lizenz ist eingebettet. Harmony wird wie bisher aus einer eingebetteten verwalteten Assembly im Speicher geladen. Seine eingebettete MonoMod-Komponente kann auf Unix eine native Hilfsbibliothek im temporären Verzeichnis ablegen; das ist keine gewöhnliche Cachedatei. Deshalb ist „nur eine DLL installieren“ nicht identisch mit „niemals zusätzlichen Programmcode außerhalb der DLL ablegen“. Ist `/tmp` mit `noexec` eingehängt (Synology DSM 7, gehärtete Server), scheitert MonoMods Standardweg und kein Hook ließe sich setzen. [HarmonyNativeHelper](../HarmonyNativeHelper.cs) erkennt das vor dem ersten Patch über `/proc/self/mountinfo`, schreibt die Hilfsbibliothek aus Harmonys eigener Ressource nach `<DataPath>/youtube-native/`, lädt sie, legt sie per Reflection in MonoMods Cache und löscht die Datei wieder; mit ausführbarem `/tmp` greift es nicht ein, bei unbekanntem MonoMod-Aufbau bleibt der Standard. [NativeLibC](../NativeLibC.cs) bildet `DllImport("libc")` für Plugin und Harmony auf `libc.so.6` ab, wo das unversionierte `libc.so` fehlt. Der neue Resolver selbst startet, entpackt oder lädt keine ausführbaren Programme und benötigt weder yt-dlp noch Deno oder einen zusätzlichen Container. Embys eigener Transcoder bleibt für die native Ausgabe zuständig.

Normale Einstellungen, Untertiteldateien, private HLS-Manifeste und begrenzte Zustands-/Cachedateien liegen weiterhin in Embys vorgesehenen Verzeichnissen. Das Löschen der Plugin-DLL entfernt diese Daten nicht. Alte Programmpfad-/Updater-Felder werden nur für die XML-Kompatibilität eingelesen, beim Speichern geleert beziehungsweise deaktiviert und nicht ausgeführt. Änderungen des Abrufcodes werden als neue Plugin-DLL ausgeliefert; es gibt keinen separaten Laufzeit-Updater für den Abrufcode (das Plugin-Update ersetzt die ganze DLL, siehe `YouTubePluginUpdater`). Verwalteter Code ist kein Nachweis eines tatsächlichen Windows-/macOS- oder vollständigen Clienttests.

Die temporäre native Bibliothek ist ein dokumentiertes Verhalten von [MonoMods Unix-Hilfsbibliothek](https://monomod.dev/api/MonoMod.Switches.HelperDropPath.html). Sie darf nicht mit einem separat installierten oder gestarteten YouTube-Resolver gleichgesetzt werden, bleibt aber eine ausdrückliche Ausnahme von einer vollständig dateilosen Laufzeit.

[YouTubeRequestBackoff](../YouTubeRequestBackoff.cs) lässt neue Auflösungen frühestens alle fünf Sekunden und höchstens 120-mal pro gleitender Stunde starten. Das sind konservative lokale Grenzen, keine zugesicherten YouTube-Kontingente. Eine verweigerte Player-Antwort beendet den Abruf. HTTP 403/429 oder eine ausdrückliche Bot-Prüfung lösen zusätzlich eine begrenzte gemeinsame Pause aus; ein gelöschtes oder alters-, konto- beziehungsweise regionsbeschränktes Video sperrt dagegen nicht alle anderen Videos. Es gibt keinen Wechsel auf eine andere Clientidentität. Cachetreffer werden nicht künstlich verzögert. Es gibt weder importierte Account-Cookies noch Identitäts-/IP-Wechsel oder einen PO-Token-Dienst zur Umgehung von Ablehnungen. Der Abruf hängt weiterhin von YouTubes aktuellen Anforderungen ab; eine Sperrfreiheit oder offiziell garantierte sichere Abrufrate ist nicht bekannt.

[YouTubeDirectHttp](../YouTubeDirectHttp.cs) beschränkt Quellen auf erlaubte HTTPS-Hosts, validiert Redirects und Header und bindet Verbindungen an geprüfte öffentliche DNS-Adressen. IPv4 wird bevorzugt, weil ein nicht funktionsfähiger IPv6-Pfad unnötige Startverzögerung erzeugen kann. Signierte Medienadressen gehören weder in öffentliche Logs noch in die Karte.

Der Direktmodus unterstützt derzeit abrufbare Videos und abgeschlossene Livestreams, nicht laufende oder angekündigte Livestreams. Die API-Oberfläche kann solche Live-Einträge weiterhin anzeigen; die Auflösung lehnt sie ausdrücklich ab, ohne auf die YouTube-App zurückzufallen. Diese Grenze betrifft den neuen Direktmodus, nicht die unabhängigen Such-/Metadatenfunktionen.

[EmbyPatchSafety](../EmbyPatchSafety.cs) prüft vor jedem Harmony-Patch die IL der Zielmethoden. Emby 4.11.0.18 verschleiert und schützt Teile des Servers: geschützte Methoden rufen Funktionen auf Modulebene (String-Entschlüsselung mit `Assembly.GetCallingAssembly`). Ein Patch darauf lässt den Server endlos rechnen. Der Patch läuft als Kopie in einer dynamischen Assembly, und der JIT kann kleine Aufrufziele in diese Kopie einbetten. Deshalb prüft die Sperre das Ziel und alle Aufrufziele im selben Modul, die der JIT einbetten könnte (bis 128 Byte IL oder `AggressiveInlining`, drei Ebenen tief). Ruft eines davon eine solche Funktion auf, bleibt die ganze betroffene Funktion aus. Ein verschleierter Name allein sperrt nicht mehr: Emby 4.11.0.19 schützt deutlich weniger Methoden (Emby.Server.Implementations 907 statt 5.255) und lässt `IDtoService`, `IUserViewManager` und `IChannelManager` ungeschützt bei verschleierten Typnamen. `EmbyChannelBinding` findet das private `ChannelManager.GetChannelProvider(Channel)` über die Form (einzige Methode `IChannel(Channel)`), `YouTubePersonalVisibility` die privaten `SetUserAndParents` und `GetWhereClauses` ebenso; die Strukturprüfungen dort bleiben der Nachweis. Bleiben die Transcoder-Hooks deshalb oder wegen geänderter Signaturen dauerhaft aus (`YouTubeDirectSeekCompatibility.PermanentlyUnavailable`), liefert der Direktmodus HLS-Quellen ohne Hooks: die kombinierte Master-Playlist (Videovariante plus Audio-Rendition) wird über den Loopback-Proxy unter `/hls/<token>.m3u8` als gewöhnliche HTTP-Quelle ausgeliefert (Audio Index 0, Video Index 1). Dabei entfallen Spurwahl, Bildraten-/Höhen-/Kanalgrenzen und Codec-Vorzug; Quellen ohne HLS-Master schlagen fehl. Typsuche, Signaturen der Codec-Wahl und `SetVideoArguments` sind bewusst nicht an Namen oder eine Versionsobergrenze gebunden, sondern an Form und eindeutige Treffer.

`YouTubeDirectPlayback` begrenzt Quellen und Ausgabe innerhalb der DLL auf höchstens 2160p (seit 2.1.1.0). Standard ist 1080p (`DefaultHeight`, seit 2.1.1.3), 4K wählt man im Feld „Maximum quality“. [YouTubeDirectQualityPolicy](../YouTubeDirectQualityPolicy.cs) ist die gemeinsame Quelle für Default, Deserialisierung, Speichern und Runtime. Über 1080p kommt eine VP9-Leiter (fMP4) zum Einsatz, sonst AVC; die Familie gilt für die ganze Wiedergabe. Über 1080p nur mit GPU-Entpacken und passender Bitrate; das Feld „Maximum quality“ der Einstellungsseite setzt die Obergrenze (seit 2.1.1.1). Emby kann aufgrund seiner Geräte-/Bitratenverhandlung eine kleinere Ausgabe wählen.

Die Auflösungsgrenze ist kein Bitratenlimit. Das Plugin verändert `MaxStreamingBitrate` weder im Request-DTO noch in der Query: Clientvorgaben und Embys globale Einstellungen bestimmen die Ausgabe. Auch hohe automatische Vorgaben bleiben erhalten; das Plugin misst nicht das Client-WLAN. Das separat gemessene Server-CDN-Budget darf größer als die Ausgabe sein: Eine 1080p-Quelle mit höherer Bitrate kann nach der Transcodierung eine kleinere Ausgabe ergeben. Ist keine Quelle innerhalb des gemessenen Budgets vorhanden, bleibt die kleinste kompatible Variante der Fallback, keine Zusage einer harten Eingangsgrenze. Nach Änderungen sind der native Transcoding-Link und der tatsächlich gestartete Encoder zu prüfen, nicht nur die Auflösung der Quelle. Die Einstellungen zeigen nur den Wiedergabemodus; alte Höhenfelder bleiben für bestehende Konfigurationen kompatibel, sind aber nicht mehr im Formular editierbar.

Bei gleicher Auflösung bevorzugen die HLS-/HTTPS-Selektoren bekannte Quellen bis 30 fps vor höheren Bildraten. Der pfadgesicherte Postfix auf `EncodingJobInfo.GetTargetFramerate(string,bool)` begrenzt die native YouTube-Zielrate auf 30 fps. Er berücksichtigt explizite Framerate-Optionen; eine alleinige Maxframerate-Option wäre übersteuerbar. Für optionale/null Rückgaben wird Embys eigener normalisierter Quellratenpfad verwendet, nicht eine erfundene Rate. VAAPI übernimmt diese optionale Zielrate nicht in jedem Pfad: Ein zusätzlicher Postfix nach `TranscodingCommandBuilder.SetVideoArguments` setzt deshalb die abschließende Streamoption `Output0.Video0.Options.r`, die als `-r:v:0` serialisiert wird. Bereits niedrigere positive Dezimal-/Bruchraten bleiben erhalten; unbekannte nichtleere Ausdrücke werden nicht umgedeutet. Kleinere Zielraten, unbekannte Quellen ohne Zielrate, Static/Copy und fremde Medien bleiben nativ. Bereits laufende validierte Direktquellen behalten die Begrenzung nach Abschalten des Direktmodus. Tatsächliche Segment-FPS, Keyframes und Segmentdauer müssen gemeinsam geprüft werden, nicht nur eine gemeldete Zielrate. Das verringert die zu erzeugende Bildzahl, ist aber kein Nachweis, dass beliebige Hardware oder Netzwerkstrecken jede Wiedergabe schaffen. Der native HLS-Master enthält weiterhin nur eine Qualitätsstufe, kein nahtlos wechselndes ABR-Angebot.

Neue native YouTube-Starts erhalten schon vor Embys Sprachwahl `SubtitleStreamIndex=-1`; die erzeugte Quelle beginnt ebenfalls mit Off. Das gilt auch für einen vom Client mitgesendeten positiven Index, weil dieser aus der automatischen Auswahl oder einer gespeicherten Auswahl stammen kann. Ohne `CurrentPlaySessionId` gilt auch ein Start an einer gespeicherten Position als neue Wiedergabe und beginnt ohne Untertitel. Innerhalb einer laufenden Wiedergabe kennzeichnet `CurrentPlaySessionId` den Spurwechsel beziehungsweise Seek/Qualitätswechsel: Hier bleibt die Auswahl einschließlich Aus erhalten. Ein vor dem Start gewählter Untertitel wird deshalb ebenfalls zurückgesetzt; Einschalten erfolgt nach dem Start. Clients müssen ihre laufende Wiedergabe beim Wechsel korrekt kennzeichnen. Andere Medien und globale Benutzerpräferenzen werden nicht geändert. Es gibt keinen Timer, der eine manuelle Auswahl nachträglich ausschaltet.

Emby übernimmt angeforderte Spurindizes nur bei passender `MediaSourceId`. Fehlt diese bei einem eigenen Direktvideo, bindet der Request-Prefix sie vor der Verhandlung an dessen kanonische Direktquelle; eine ausdrücklich andere Quellen-ID bleibt unverändert. Dadurch erreicht auch `-1` Embys tatsächliche URL-Erzeugung, statt nur die sichtbare Auswahl zu ändern. Eine bereits in der Query vorhandene passende ID kann in den POST-DTO übernommen werden.

GET-Metadaten ohne Geräteprofil durchlaufen keine solche Wiedergabeverhandlung. Nur bei Quellen ohne `TranscodingUrl` projiziert der Postfix deshalb den anfänglichen Off-Standard auf Kopien. Bei einer bereits vorbereiteten Wiedergabe bleibt Embys echte Auswahl unverändert: Eine Antwort darf nicht Aus anzeigen, während ihre URL weiterhin Untertitel anfordert. Fortlaufende Sitzungen erhalten keine Defaultkorrektur. Eine GET-Detailantwort ohne Transcoding-URL beweist keine erfolgreiche Wiedergabe.

[YouTubeSourceBudget](../YouTubeSourceBudget.cs) wählt beim Start/Neustart eine AVC/AAC-HLS-Variante anhand einer kurzen begrenzten Messung echter Mediendaten zwischen Server und CDN. Die bevorzugte Manifestvariante wird zuerst validiert; ein beschädigter Master darf nicht durch eine Rückstufung versteckt werden. Die Probe liest bis zu 2 MiB eines Segments; als Durchsatz zählt die Zeit ab dem ersten Datenblock, damit Verbindungsaufbau und Anfragelatenz eine kurze Probe nicht drücken. Das Bitratenbudget lässt 40 Prozent Messreserve. Landet die Wahl unter 720p, obwohl die Quelle mehr anbietet, folgt sofort eine zweite, von allen Wartenden geteilte Messung; der bessere Wert gilt (gleiche Regel im adaptiven Weg). Jede Startwahl schreibt eine Logzeile mit gewählter Stufe, bester kompatibler Stufe und Budget beziehungsweise Fallback-Grund. Bei unbekannter Kapazität gilt höchstens 480p, wenn vorhanden, sonst die niedrigste kompatible Variante. Die Messung einschließlich Warteschlange dauert höchstens 1,8 Sekunden; sie wird kurzzeitig zwischen Abrufen derselben Route geteilt. Diese Startentscheidung misst nicht das Client-WLAN, garantiert keine ruckelfreie Wiedergabe und ist kein kontinuierliches ABR.

Die Medien-Playlist darf für diese Messung bis zu 16 MiB und 16.384 Segmente enthalten: lange Videos wiederholen signierte absolute URLs und können dadurch mehrere MiB große Listen besitzen. Die gesamte Liste bleibt validiert; Frist und Parallelität der Messung bleiben unverändert. Nur der dafür bestimmte Medien-Playlist-Abruf erhält diese größere Grenze; gewöhnliche HTTP-/Range-Abrufe bleiben bei höchstens 4 MiB, Untertitel zusätzlich bei ihrer engeren 2-MiB-Grenze. HLS-BANDWIDTH wird auch als konservative Obergrenze der Video-Stream-Bitrate angegeben, damit die echte Quellinformation bei der nativen Transcode-Planung nicht fehlt; es ist keine zusätzliche feste Client- oder Server-Bitratenbegrenzung.

Es entsteht ein privater HLS-Master mit genau einer Video-Variante. Separate Audiogruppen werden als eigene, kleine Einspur-Manifeste angeboten; eingebetteter Ton ohne separate Gruppe bleibt beim Video. Die Varianten in diesen privaten Manifesten zeigen nicht direkt auf YouTubes Media-Playlists, sondern auf den Loopback-Server von [YouTubeDirectRangeProxy](../YouTubeDirectRangeProxy.cs) (`/hlsm/<token>.m3u8`, eine Fähigkeit je Upstream-Playlist und Header-Satz, damit das Manifest unter seinem Inhalts-Hash gleich bleibt). Der liest die Playlist, benennt jedes Segment nach seiner Mediensequenz um (`/hlss/<token>/<nr>.ts`) und reicht es beim Abruf direkt durch (kein Puffern, sonst verzögert jedes langsame Segment den Start über Embys 15-s-Grenze). Bricht die Übertragung ab, setzt er per Range-Anfrage an der erreichten Stelle fort; insgesamt höchstens drei Versuche, 10 s ohne Daten gilt als Abbruch. Grund: Embys ffmpeg (mbedtls) scheitert gelegentlich am TLS-Handshake zu einzelnen Segmenten und überspringt sie dann still; beim Video mit getrenntem Ton ergab das nach dem Spulen 1,7–4,7 s Versatz. Playlists mit `EXT-X-MAP` oder `EXT-X-BYTERANGE` werden unverändert mit absoluten YouTube-URLs weitergegeben, `EXT-X-KEY` ist ein Fehler. Der HLS-Eingang erlaubt dafür zusätzlich `http` in `protocol_whitelist`. Der hookfreie Weg bleibt unverändert. Der Manifestcache ist auf 4.224 Dateien und zusammen 64 MiB begrenzt. Ein vom Resolver gelieferter `hls_manifest_url` wird als tatsächlicher Master gelesen; Auflösung und Codecs kommen aus seinen Einträgen, nicht aus erfundenen Formatfeldern. Ein vorhandener, aber ungültiger oder verweigerter Master führt zum Fehler und wird nicht durch HTTPS-Auswahl umgangen. Ausnahme ist ein Master mit Schlüsselangaben (`#EXT-X-SESSION-KEY`/`#EXT-X-KEY`, etwa FairPlay `skd://`): Seine Renditionen sind verschlüsselt und hier nie abspielbar, deshalb nimmt die Wiedergabe dann die unverschlüsselten adaptiven Formate desselben Videos. Der Resolver übernimmt keine Formate mit `drmFamilies`; entschlüsselt wird nichts. Ohne native Hooks gibt es keinen solchen Ausweg und die Quelle schlägt fehl. Quellen mit getrennter Tonspur (adaptive Http-Quelle wie HLS-Master mit eigener Audiogruppe) muss Emby immer umrechnen: Kopiertes Video beginnt beim Suchen am vorherigen Keyframe, der getrennte Ton sucht genau, `YouTubeDirectSeekCompatibility.Apply` lehnt `copy` deshalb ab. Kanalvideos verbieten das Kopieren schon in PlaybackInfo (`AllowVideoStreamCopy=false`); native Trailer laufen nicht über diesen Weg. Darum setzt ein Prefix an `EncodingHelpers.TryVideoStreamCopy` für genau diese eigenen Quellen `BaseRequest.AllowVideoStreamCopy=false`, so wie Embys eigene ForceTranscoding-Vorgabe. Quellen ohne getrennten Ton und alle fremden Quellen behalten Embys Kopierentscheidung.

Ohne HLS-Master wählt [YouTubeAdaptiveSourceBudget](../YouTubeAdaptiveSourceBudget.cs) echte HTTPS-Repräsentationen, bevorzugt AVC/AAC. Eine begrenzte Bytebereichsprobe misst die Server-CDN-Strecke: Die ersten 64 KiB öffnen ungemessen die Verbindung, gemessen werden die folgenden bis zu 1 MiB; unbekannte oder zu schwache Kapazität führt zu einer konservativen Auswahl. Video plus Audio zählen zum Budget. Gemeinsame Probes, Cache, Warteschlange, Datenmenge und Frist sind begrenzt. Auch das ist eine Startentscheidung und kein fortlaufender Qualitätswechsel. Ungültige Quellen oder inkompatible Formate lösen keinen Rückfall in die YouTube-App aus.

Signierte HLS-URLs besitzen eine begrenzte Gültigkeit. Der kurze Resolvercache verhindert ihre unbegrenzte Wiederverwendung bei neuen Starts; ein bereits laufender HLS-Auftrag erneuert seine eingebetteten URLs jedoch nicht automatisch. Ein stundenlanger Wiedergabetest und die Wiederaufnahme nach Ablauf sind daher eigene Prüffälle, keine durch das Start-Gate bewiesene Eigenschaft.

Die HLS-Auswahl filtert die Varianten der gewählten Familie (AVC bis 1080p, über 1080p VP9) vor der Qualitätsrangfolge. Eine daneben angebotene höhere VP9-/WebM-Variante blockiert somit passendes AVC-HLS nicht. Fehlgeschlagene Messungen ergeben eine ausdrücklich konservative Startwahl, während ungültige Medienidentität oder ein beschädigter Master weiterhin Fehler bleiben.

[YouTubeDirectRangeProxy](../YouTubeDirectRangeProxy.cs) vermittelt ausgewählte HTTPS-Dateiquellen innerhalb des Emby-Prozesses über einen ausschließlich an Loopback gebundenen HTTP-Listener. Hintergrund: Bestimmte YouTube-CDNs lehnen offene oder zu große Bytebereiche mit HTTP 403 ab; das installierte FFmpeg 5.1 kann diese Abrufe nicht selbst in kleine Anfragen aufteilen. Der Adapter übersetzt normale GET-/HEAD-/Range-Anfragen in begrenzte Teilabrufe, ohne das gesamte Video vorab herunterzuladen. Undurchsichtige registrierte Quellpfade ersetzen die signierten Adressen im nativen Encoder. Es gibt keinen frei übergebenen URL-Parameter, keinen öffentlichen Plugin-Endpunkt und keinen vollständigen Mediendatei-Cache. Der genaue Range-, Größen-, Ablauf- und Abbruchvertrag ist im Adapter implementiert und separat zu testen; ein erfolgreicher Download des ersten Blocks beweist keine funktionierende Wiedergabe nach einem Seek.

Adaptive Qualität (seit 2.1.1.0): Im nativen HLS-Weg meldet die Quelle die beste kompatible AVC-Variante, die Startstufe kommt aus der Startmessung. `YouTubeDirectManifest.Ladder` liefert alle Varianten bis `DirectPlaybackMaxHeight`; `YouTubeDirectRangeProxy.RegisterAdaptiveGroup` hängt sie als Gruppe an die Loopback-Playlist der Startvariante. Jede `/hlss/`-Anfrage wird aus der Variante bedient, die der geglättete Durchsatz (ab erstem Byte, 60 % Reserve) trägt; runter sofort bei Segmenten über 80 % Echtzeit, hoch eine Stufe nach zwei guten Segmenten. Gewechselt wird erst, wenn [YouTubeAdaptiveOutput](../YouTubeAdaptiveOutput.cs) im fertigen ffmpeg-Befehl (`FfmpegCommand.BuildCommandLine`) eine feste Ausgabegröße gesetzt hat: Software-`scale` am Anfang der Kette plus `-reinit_filter 0` am Eingang, oder `-s:v:0` ohne Kette. Bei GPU-Entpacken (`-hwaccel vaapi|qsv|cuda`, Kette beginnt mit `scale_vaapi`/`scale_qsv`/`vpp_qsv`/`scale_cuda`) bekommt dieser Filter die Größe (eine von Emby gesetzte bleibt) und der Encoder `-noautoscale`; ohne Kette (Emby mappt `0:0` direkt) setzt das Plugin eine eigene `scale_vaapi@yt`-Kette ein (seit 2.1.1.2); QSV und CUDA sind ohne echte Hardware eingebaut. Bei Software-Entpacken bleibt das Ziel bei 1080p (kurze Seite), über 1080p nur, wenn Embys Videobitrate es trägt (2160p ab 10 Mbit/s, 1440p ab 6 Mbit/s). Die Quelle meldet `PixelFormat` yuv420p/8 Bit (nur 8-Bit-SDR-Varianten), sonst entpackt Emby nie auf der GPU. Die VP9-Leiter gibt es erst ab Emby 4.11, weil ffmpeg 5.1 YouTubes VP9-fMP4 nicht stabil liest. Nach jedem Playlist-Abruf kommt das erste Segment aus der Startvariante. Andere Befehlsformen lassen die Gruppe auf der Startstufe. Embys Optionsmodell kennt diese ffmpeg-Optionen nicht, deshalb wird der Befehlstext angepasst, nur für eigene Manifeste.

Verweigerte Segmente (seit 2.1.1.6): Scheitert ein `/hlss/`-Segment, bevor ein Byte gesendet ist (nach drei Versuchen, bei HTTP 403/404/410 nach einem), sperrt der Proxy die Stufe 2 Minuten (`AdaptiveGroup.FailedUntil`) und liefert dasselbe Segment aus der nächsten freien Stufe, höchstens aus zwei anderen Stufen mit je einem Versuch (`FallbackAsync`); ein gescheiterter Ausweichversuch sperrt nur bei 403/404/410. Die Gruppe wechselt mit, `PickAsync` und `Observe` meiden gesperrte Stufen. Kein Ausweichen beim ersten Segment nach einem Playlist-Abruf, vor der Ausrichtungsprüfung oder ohne aktiven Wechsel; eine unbekannte Segmentnummer oder ein abgebrochener ffmpeg-Leser sperrt nichts. Die Logzeile „HLS segment failed“ nennt HTTP-Status oder Ausnahmetyp (`YouTubeDirectHttp.SegmentRefusedException`), nie die URL.

`DirectPlaybackH264MaxHeight` ist eine zusätzliche serverseitige Ausgabegrenze für H.264, keine niedrigere Quellwahl. Sie kann kleiner als die normale Grenze eingestellt werden. Alle nativen YouTube-Ausgabecodecs bleiben dennoch unter der allgemeinen 1080-Grenze. Der Postfix auf `EncodingHelpers.ApplyCodecResolutionLimits` greift nach der tatsächlichen Codec-Auswahl und begrenzt lokale Auflösungsoptionen; Geräteprofile und Stream-URLs werden nicht umgeschrieben. Strengere Clientgrenzen und fremde Medien bleiben unverändert. Der native Encoder erhält die Seitenverhältnisse innerhalb der begrenzten Abmessungen. Änderungen gelten für neue Encoding-Aufträge, nicht als ungefragter Eingriff in einen laufenden Encoder.

Ein Prefix auf `BaseStreamingService.GetOutputVideoCodec` bevorzugt für validierte eigene Direktquellen H.264, sofern der Client es tatsächlich ankündigt. Er legt eine neue auftragslokale Codec-Liste an, ohne Fähigkeiten hinzuzufügen. Der originale Emby-Selektor, Untertitelbehandlung und strengere H.264-Grenzen bleiben maßgeblich; fremde Medien und gemeinsam genutzte Profile werden nicht verändert. Anlass ist ein reproduzierter HEVC-Ausgabepfad, dessen 1080p-Quelle als 1088 Zeilen mit grünem unteren Rand ausgegeben wurde. Die Kompatibilitätswahl repariert nicht pauschal den zugrunde liegenden Treiber und ersetzt keinen Gerätetest.

Die Audio-Hooks auf `EncodingHelpers.GetOutputAudioCodec` und `GetNumAudioChannelsParam` gelten ebenfalls nur für kanonische Direktquellen mit zusätzlich geprüftem Pfadbesitz. Für bekannte Mono-/Stereospuren und unbekannte Kanalangaben wird vorhandenes AAC in einer neuen Argumentliste bevorzugt; die originale Emby-Auswahl einschließlich Copy-Prüfung bleibt aktiv. Bekannte Monoquellen bleiben einkanalig, Stereo bleibt höchstens zweikanalig, kleinere native/Clientgrenzen bleiben erhalten. Unbekannte Kanäle erhalten eine zweikanalige Ausgabeobergrenze, keine erfundenen Quellmetadaten: HLS kann CHANNELS weglassen, worauf Emby sonst sechs Kanäle und AC3 wählen kann. Unbekannter tatsächlicher Monoton kann bei dieser Fallback-Regel trotzdem zweikanalig ausgegeben werden. Erkannter Mehrkanalton erhält keine zusätzliche Zweikanalgrenze; Copy-Ausgabe und fremde Medien behalten ihre native Behandlung.

[YouTubeAudioTracks](../YouTubeAudioTracks.cs) gruppiert tatsächliche Audioidentitäten, wählt eine kompatible Repräsentation je Spur und vergibt stabile positive Indizes getrennt von der Videospur. Explizit belegte Originalspuren werden bevorzugt; andernfalls bleibt YouTubes Default maßgeblich. Sprache allein beweist weder Original noch KI-Synchronisation. Die Auswahl enthält höchstens 32 Spuren; Kollisionen und mehrdeutige Identitäten werden nicht still einer anderen Spur zugeordnet. HLS erzeugt getrennte private Video-/Audiomanifeste, HTTPS getrennte registrierte Fähigkeiten. Der native Mapping-Hook fügt ausschließlich den ausgewählten Audioeingang hinzu und übernimmt dessen Zeitbasis beim Fortsetzen und Spurwechsel. Nicht ausgewählte Spuren laden keine Medien. Der Range-Adapter begrenzt die Registry auf 1.024 Einträge; aktive Request- und Chunk-Grenzen steigen dadurch nicht.

In Emby 4.10.2 ruft `AttachMediaSourceInfo` die Audiocodecauswahl vor dem Setzen von `EncodingJobInfo.MediaSource` auf. Der pfadgesicherte Audio-Hook darf dort noch nicht eingreifen; die angebotene Codec-Liste im Transcoding-Link bleibt vollständig. `PreferNativeYouTubeAudio` zieht deshalb für identifizierte native YouTube-Anfragen vorhandenes AAC schon in Video-/Streaming-/HLS-Profilen vor. Das geschieht nur in Kopien des Geräteprofils, seines Transcoding-Arrays und der geänderten Profilobjekte; unveränderte Felder, Codecbedingungen und kleinere Grenzen bleiben erhalten. Die Quellkanalzahl ist an diesem frühen Punkt noch unbekannt: AAC kann auch bei Mehrkanalton bevorzugt werden, sofern Embys originale Bedingungen es erlauben. Es wird keine AAC-Fähigkeit ergänzt. Ohne übergebenes Geräteprofil ist dieser frühe Schritt wirkungslos; tatsächlicher Link und Encoder müssen deshalb beide geprüft werden.

`YouTubeDirectSeekCompatibility` gleicht bei getrennten Eingängen Startzeit und erlaubte HTTP-Optionen ab. Der Hook bindet über exakte Signaturen und ist auf die Emby-Linie 4.9 bis 4.11 (geprüft: 4.9.1.90, 4.10.2.0, 4.11.0.13, jeweils echter Transcode mit Sprung) und die kanonische Direktquellen-ID begrenzt. Lässt er sich nicht installieren (andere Versionslinie oder geänderte Signaturen), gilt der Direktmodus als aus: `YouTubeDirectPlayback.Enabled` verlangt `YouTubeDirectSeekCompatibility.Available`, Videos laufen dann über den YouTube-Player statt mit einem Fehler zu enden; ein gescheiterter Installationsversuch wird höchstens einmal je Minute wiederholt. Andere Medienquellen bleiben unverändert. Eine bereits erzeugte Direktquelle behält ihre notwendige Synchronisierung auch nach Abschalten des globalen Schalters. Der Prefix gegen Videokopie sitzt auf jeder `TryVideoStreamCopy`-Überladung mit Zustand als erstem Argument; 4.11 ruft nur die Form mit `ffmpegManager` auf. Lehnt Emby die Wiedergabe selbst ab (`ErrorCode`, etwa `PlanLimitExceeded` in 4.11.0.24), reicht der PlaybackInfo-Postfix diese Antwort unverändert durch. Videostreamcopy wird für native YouTube-Starts nicht verwendet: unterschiedliche Keyframe-Anfänge können beim Spulen trotz gleicher `-ss`-Werte Bild und Ton versetzen. Dies verursacht echte Transcoding-Last. Auch `SupportsDirectPlay` und `SupportsDirectStream` sind aus: der native `original.hls`-Pfad würde den privaten Master unverändert ausliefern und kann die angeforderte Startposition sowie die externe Untertitel-Zeitbasis umgehen. Der Direktmodus benutzt daher ausschließlich Embys Transcoding-Zeitachse, ohne wiederholte nachträgliche Seek-Kommandos.

Für private HLS-Manifeste setzt derselbe Hook eine eng begrenzte FFmpeg-Protokollfreigabe. Die Quellen-ID allein genügt nicht: Container, Dateiprotokoll, tatsächlicher Eingangspfad, eigener Manifestordner, SHA-Dateiname und fehlende Symlinks müssen übereinstimmen. Ohne diese Freigabe erlaubt FFmpeg bei einer lokalen Manifestdatei keine eingebetteten HTTPS-Abrufe. Der PlaybackInfo-Postfix entfernt außerdem statische Watch-Quellen ausdrücklich: Emby fängt Fehler dynamischer Channel-Provider ab und würde sonst trotz fehlgeschlagener Auflösung den gespeicherten Watch-Link zurückgeben.

Falls eine angepasste Serverlaufzeit `FastVodSegmentLengthPolicy` enthält, erhält ein optionaler, genau gebundener Hook für validierte Direktquellen die ursprüngliche Segmentdauer. Diese vorhandene Anpassung konnte nach der H.264-Auflösungsbegrenzung drei Sekunden auf eine Sekunde verkürzen, ohne die Wiedergabeliste passend zu ändern: Segment 40 bedeutete dadurch 40 statt 120 Sekunden. Die Korrektur verändert weder normale Medien noch Stock-Emby ohne diese Zusatzklasse. Ein Seek-Test muss deshalb Playlist, Encoder-Eingangspositionen und tatsächlich erzeugte Zeitstempel gemeinsam prüfen.

[YouTubeDirectSubtitles](../YouTubeDirectSubtitles.cs) lädt vorhandene originale manuelle und automatisch erzeugte Untertitel als geprüfte VTT-Dateien. Automatische Übersetzungsvarianten werden nicht vervielfacht. Inhaltsadressierte Dateien werden nicht unter laufenden Lesern überschrieben. Sprach-/Track-Identitäten erhalten deterministische positive Int32-Indizes; erkannte Hashkollisionen werden vollständig ausgelassen. Cache, Spuranzahl, Parallelität und Abrufzeiten sind begrenzt. Bei unbekanntem Sessionzustand wird nicht aggressiv aufgeräumt. Emby erhält normale externe Subtitle-Tracks; Auswahl und `-1` für Aus bleiben Benutzer-/Cliententscheidung. Eingebrannter Text im Videobild kann dadurch nicht entfernt werden.

[YouTubeCaptionNormalizer](../YouTubeCaptionNormalizer.cs) erzeugt aus YouTube-VTT eine einfache VTT-Darstellung ohne Karaoke-Zeitstempel und Layout-Markup. Absolute Cuezeiten, Überlappungen und wiederholter gesprochener Text bleiben erhalten; Transport-Zeitstempel werden nicht erfunden. Syntaktisch gültige leere ASR-Cues werden ausgelassen, ohne die Endzeit anderer Cues zu verändern; fehlerhafte Zeitstempel oder Markups bleiben Fehler. Die Formatversion gehört zum Datei-Cache, nicht zur stabilen Spur-ID. Eine Normalisierung beweist noch keine sichtbaren Untertitel auf jedem Gerät.

[YouTubeSubtitleDelivery](../YouTubeSubtitleDelivery.cs) wählt bei nachgewiesenen Direktquellen die native Texteinarbeitung statt des externen Client-Renderers (geprüft auf 4.10.2.0 und 4.11.0.19). Die Bindung hängt nicht mehr an der Version: Typen werden über den vollen oder eindeutigen einfachen Namen gefunden (4.11.0.18 hat Demands und Codec-Typen nach `Emby.MediaEncoding.Model` verschoben), die privaten `CreateTextSubtitleStreamSource` und `AddLegacySoftwareSubtitleBurnInFilter` über ihre eindeutige Signatur, die Video-Pipelines als alle konkreten Ableitungen von `PipelineBuilderBase` (4.10.2: fünf, 4.11.0.19: nur Software). Das Emby-Image hat keine Systemschriften; libass sucht für den Standardstil Arial, findet ohne fontconfig keinen Ersatz und zeichnet nichts. Vor dem Einbrennen setzt das Plugin deshalb `FontName=<Familienname>` der ersten Schrift aus `DefaultFontFolder` (gelesen aus deren `name`-Tabelle, z. B. „Go Noto Kurrent-Regular“), sofern der Stil keinen Font nennt. Geräteprofile werden nur auftragslokal kopiert; ein zusätzlich gesicherter `StreamBuilder.GetSubtitleStreams`-Hook deckt GET und nachträglich geladene Profile ab. Die Spurauswahl und Aus bleiben unverändert. Das ist ein Kompatibilitätsweg für Clients, die gültige VTT-Dateien abrufen, aber nicht anzeigen, kein Beweis für deren genaue Renderer-Ursache.

Bei getrenntem Audio liegt Embys zusätzliche Untertitelquelle nicht mehr an Eingang 1. Ein eng begrenzter Hook auf `CreateTextSubtitleStreamSource` nimmt ausschließlich die neu hinzugefügte, pfadgeprüfte Caption-Quelle. Zusätzlich benutzt die eigene Caption-Demand Embys Legacy-libass-Renderpfad: Die native Hardware-Verarbeitungsplanung markiert nur diesen Schritt als Software; Download, Upload, Zeitstempel und Hardware-Encoding bleiben in Embys Pipeline. Einträge fremder Medien oder fremde Caption-Pfade bleiben unangetastet. Erst wenn sämtliche exakten Signaturen gebunden sind, wird diese Policy aktiviert; sonst wird die Unverfügbarkeit protokolliert und die bisherige externe Zustellung bleibt erhalten. Ausgewählte Untertitel werden so Teil des erzeugten Bildes, können aber über einen neuen nativen Encoding-Auftrag wieder ausgeschaltet werden. Das kann beim Umschalten einen kurzen Neuaufbau der Wiedergabe erfordern.

[YouTubeDirectMetadata](../YouTubeDirectMetadata.cs) übernimmt ausschließlich erlaubte Felder bereits erfolgreich aufgelöster Metadaten in einen begrenzten 15-Minuten-Cache. Lesen verlängert das Alter nicht. Fehlende Zähler bleiben unbekannt, während echte Nullwerte angezeigt werden dürfen. Aufrufe, Likes und Kommentare erhalten jeweils eine Zeile und vor der eigentlichen Beschreibung folgt eine Leerzeile. Browsing löst dafür keine zusätzlichen Medienauflösungen aus; bestehende API-Prüfungen für Verfügbarkeit und Region bleiben bestehen.

Validierte YouTube-Kapitel werden als native `ChapterInfo` ausgegeben. Der verwaltete Resolver berücksichtigt echte Kapitelmarker einschließlich numerischer Zeichenketten und kann dafür höchstens einen zusätzlichen, begrenzten Watch-Seitenabruf verwenden. [YouTubeChapterDtoInterceptor](../YouTubeChapterDtoInterceptor.cs) projiziert bereits vorhandene Kapitel auf die tatsächlichen Item-DTOs, bevor der Client seine Detailseite zwischenspeichert; dieser Hook startet keine Netzwerkanfrage. Wenn noch keine Resolver-Kapitel vorliegen, erkennt [YouTubeDescriptionChapters](../YouTubeDescriptionChapters.cs) ausschließlich einen zusammenhängenden Kapitelblock mit mindestens drei benannten, aufsteigenden Zeitmarken ab null und mindestens zehn Sekunden je Kapitel. Beliebige einzelne Zeitcodes oder Links werden nicht in Kapitel umgedeutet. [YouTubeChapterSync](../YouTubeChapterSync.cs) kann Kapitel zusätzlich am exakt identifizierten Kanal-Item hinterlegen. Besitzfingerprints, Herkunft und eine eng begrenzte ursprüngliche Kapitelkopie schützen manuell bearbeitete oder gelöschte Kapitel; Intro-/Credit-Marker werden nicht als gewöhnliche Kapitel ersetzt. Validierte Resolver-Kapitel werden nach einem Cacheablauf nicht durch den Beschreibungs-Fallback herabgestuft. Fehlende Extraktionsdaten sind kein Löschauftrag.

`ApplyPreferredChapters` übernimmt anschließend geschützte Datenbankkapitel in die passende Wiedergabequelle. Eine leere Datenbank darf frisch aufgelöste Kapitel nicht verdrängen, außer ein Besitznachweis belegt eine manuelle Löschung. Ein erneuter Vergleich vor dem Speichern reduziert konkurrierende Bearbeitungsrennen, ersetzt aber keine atomare Datenbankoperation gegenüber fremden Editoren. Ob und wo eine konkrete App Kapitelknöpfe darstellt, bleibt ein eigener Clienttest.

Die Kapitel-Besitzprüfung akzeptiert neben dem reinen Watch-Link auch die tatsächlich von `GetYouTubeWatchUrl` gespeicherten Parameter `playsinline=1&enablejsapi=1`. Host, Video-ID, Provider-/ExternalId-Tupel und restliche URL-Struktur bleiben eng geprüft. Ein Test nur mit einem vereinfachten Watch-Link deckt den produktiven Itempfad nicht ab.

Tests gegen Embys PlaybackInfo müssen sowohl fehlende als auch passende und ausdrücklich fremde `MediaSourceId` abdecken. Beim manuellen Einschalten gehört die `CurrentPlaySessionId` der begonnenen Wiedergabe dazu. Ohne aktuelle Wiedergabesitzung setzt die Startregel den Index auf Aus; die Quellenbindung stellt sicher, dass diese Auswahl in die Verhandlung gelangt. Antwortauswahl, URL und tatsächliche Zustellung müssen zusammenpassen; bei Aus kann der native Default `null` beziehungsweise nicht serialisiert sein. Bei aktiver nativer Rendering-Policy bleibt ausgewählter Text `DeliveryMethod=Encode`; die tatsächliche Encoderausgabe muss das bestätigen. Die bestehende TV-Kompatibilität darf nicht allein aufgrund eines erfolgreichen Browser-Metadatentests entfernt werden. Weder eine angebotene Sprache noch HTTP 200 beweist sichtbaren Text: zusätzlich sind dekodierte Bilder, Cuezeit bei Resume und Off/On zu prüfen.

Die Auslieferung benutzt Embys vorhandenen SubtitleService. In der tatsächlich geprüften Version 4.10.2.0 ist dessen `GetSubtitle`-DTO als `Unauthenticated` markiert; bekannte Subtitle-URLs waren auch ohne Token lokal abrufbar. Deshalb keine Authentifizierungszusage für diese native Route. Das Plugin fügt keinen eigenen öffentlichen Resolver oder beliebigen URL-Proxy hinzu und exportiert weder signierte Videoquellen noch Zugangsdaten über Caption-Dateien. Eine Änderung von Embys allgemeinem Zugriffsvertrag ist eine gesonderte Server-/Client-Kompatibilitätsaufgabe.

Nach dem Umschalten müssen bereits geöffnete Apps vollständig neu geöffnet werden: ein zuvor geladener gepatchter YouTube-Player kann seine alte Playerauswahl sonst weiterverwenden. Der Direktmodus deaktiviert Dashboard-Umschreibungen, verspätete Resume-Kommandos und Caption-Off-Guard; API-Browsing, Such-/Playlistdaten und Metadaten bleiben unabhängig davon erhalten.

### Film- und Serientrailer (`NativeTrailersEnabled`)

Film- und Serienmetadaten führen Trailer als YouTube-Watch-URLs in `RemoteTrailers`. Emby Web übergibt sie dem YouTube-Player; Apps mit gebündeltem Player (LG webOS, Tizen) können sie nicht öffnen. Clients wählen über `LocalTrailerCount`: größer null bedeutet `GET /Users/{UserId}/Items/{Id}/LocalTrailers` und normale Wiedergabe über PlaybackInfo. [YouTubeTrailers](../YouTubeTrailers.cs) setzt dort an. Die Option ist unabhängig vom Direktmodus: `YouTubeDirectPlayback.PipelineEnabled` erlaubt Resolver, Quellenaufbau und Encoder-Hooks, wenn Direktmodus oder Trailer-Option an ist; Kanalvideos folgen weiter allein `Enabled`. Die Encoder-Hooks wirken trotzdem nur auf Quellen mit dem Präfix `youtube-direct-`.

Ein Extra unter einem Film ist für Emby kein Kanal-Item (`FindParent<Channel>`), `GetChannelItemMediaInfo` greift also nicht. Stattdessen legt `Ensure` pro YouTube-ID (höchstens fünf, dedupliziert) ein pfadloses `Trailer`-Kind mit `ExtraType.Trailer`, `IsLocked` und Provider-ID `YouTubeTrailer` an. Die GUID entsteht über `GetNewItemIdFromName` aus Besitzer-ID und Video-ID, damit dasselbe Video unter zwei Filmen keine gemeinsamen Benutzerdaten erhält; `GetNewItemId` scheidet aus, weil es den Schlüssel je nach Servereinstellung kleinschreibt und YouTube-IDs sich nur in der Schreibweise unterscheiden können. Pfadlos ist Absicht: Embys Besitzer-Validierung löscht nicht neu aufgelöste Kinder nur mit Pfad, und eine Placeholder-Quelle wird weder geprobt noch ausgeliefert. `TryGetVideoId` erkennt diese Zeilen bewusst nicht; Kanalpfade für Bilder, Sortnamen, Kapitel und Resume bleiben unberührt.

`Ensure` läuft nur im Prefix des nativen LocalTrailers-Endpunkts. Der Prefix ermittelt den wirksamen Benutzer wie die native Methode (`GetUserForRequest(Guid, false)`: angemeldeter Benutzer, nur Administratoren dürfen einen anderen angeben) und prüft die Sichtbarkeit des Besitzers; die URL-User-ID allein genügt nicht. Die Extras-Abfrage gruppiert über den Präsentationsschlüssel. Jede Version verwaltet nur eigene Zeilen (`ParentId`); Zeilen anderer Versionen zählen als vorhanden, damit die gruppierte Ansicht kein Video doppelt zeigt. Echte lokale Trailer haben Vorrang: dann legt der Besitzer keine Pluginzeilen an und entfernt seine eigenen. Vor der ersten Anlage meldet der DTO-Postfix (gleiche Ziele wie der Kapitel-Interceptor) die Metadatenanzahl, aber nur bei angefordertem nativen Zähler gleich null; `RemoteTrailers` bleiben unverändert, sonst würde ein Metadaten-Editor sie beim Speichern löschen. In Listen ohne geladene `RemoteTrailers` ändert sich nichts.

Wiedergabequelle ist `YouTubeTrailerMediaSourceProvider`, ein exportierter `IMediaSourceProvider`. Er ruft dieselbe `GetMediaSourcesAsync`-Strecke wie Kanalvideos; die Encoder-Hooks hängen am Quellpräfix `youtube-direct-` und gelten deshalb ebenfalls. Untertitelspuren werden entfernt, weil deren Auslieferung an Kanal-Items gebunden ist. Wie Embys Kanalpfad hält der Anbieter das Ergebnis fünf Minuten, damit der Streamstart nach PlaybackInfo keine zweite, womöglich andere Quelle misst; ausgegeben werden immer Kopien, weil Emby Quellen je Benutzer und Anfrage verändert. `OpenMediaSource` hat in Emby 4.9 und 4.10.2 verschiedene Signaturen; beide existieren, die 4.10-Form ist `virtual`, damit der Typ auf beiden Laufzeiten lädt (Ladetest gegen die 4.10.2-Assemblies, nicht nur Build).

Abschalten der Option entfernt beim Speichern und beim Start alle markierten Zeilen; Anlage und Abbau teilen eine Sperre und prüfen die Option darin erneut. Cinema-Mode-Intros nutzen eigene Intro-Provider und sind nicht abgedeckt. Das Emby-Trailers-Kanalplugin hängt keine Trailer an Bibliothekstitel und konkurriert daher nicht. Ob eine App den Trailerknopf zeigt und abspielt, bleibt ein Gerätetest.

## Cache, Quota und Playlist-Polling

`TryGetCachedJsonAsync` prüft Memory-Cache, Disk-Cache, gemeinsam bearbeitete Cache-Misses und begrenzten veralteten Disk-Fallback. Eine Generation verhindert, dass ein alter laufender Request nach einer Invalidierung wieder gültige Cache-Daten einträgt. `GetJsonAsync` begrenzt und wiederholt echte Requests; genau dort zählt [QuotaTracker](../QuotaTracker.cs) jeden gesendeten Versuch. Cache-Treffer verbrauchen an dieser Stelle keine zusätzliche gezählte Quota.

`InvalidateAllCache` löscht den Memory-Cache, lässt den Disk-Cache aber bestehen. `InvalidateCacheContaining` entfernt zusätzlich passende markierte Playlist-Dateien. Diese Verträge dürfen bei einer Änderung nicht verwechselt werden.

Upload-Playlists (`UU…`) haben eine Frischezeit von 55 Minuten; andere normale
Listen behalten sechs Stunden. Das verkürzt Cachealter, legt aber keinen neuen
Emby-Zeitplan an. API-Antworten sind auf 4 MiB begrenzt; geheime Request-URLs
werden weder als Memory-Schlüssel noch in Transportfehlermeldungen verwendet.

Der Poller verwendet `GetPlaylistSnapshotFreshAsync` ohne Cache und vergleicht persistierte Fingerprints. Eine erstmalige Baseline benötigt keinen unnötigen Tiefenscan; Änderungen gegenüber einer vorhandenen Baseline lösen dagegen gezielte Invalidierung und Refresh aus. Teilresultate fehlgeschlagener Abrufe dürfen keine scheinbare Playlist-Änderung vortäuschen.

Neue Uploads erkennt [YouTubeUploadWatcher](../YouTubeUploadWatcher.cs) ohne API-Quota über die öffentlichen RSS-Feeds (`/feeds/videos.xml?channel_id=` bzw. `playlist_id=`). Beobachtet wird jeder Kanal und jede öffentliche Playlist (`PL`/`OL`/`UU`), die als Ordner in der Bibliothek steht: Die Feed-Schlüssel kommen aus den gespeicherten `ExternalId`s (`channel|channelvideos|channelshorts|channellive_x_UC…`, `playlist_x_…`, auch eingepackt für geteilte und persönliche Ordner; `UU…` zählt als Kanal). YouTube-Music-Ordner (`ytmpl_x_`) sind ausgenommen. Eine Runde dauert eine Minute, ab 30 Feeds zwei Sekunden je Feed. Gescheiterte Feeds erscheinen mit gezähltem Grund (HTTP-Status, Umleitung, leerer Feed, Netzfehler) in einer Sammelzeile, die nur bei Zustandswechsel und bei Totalausfall höchstens alle 15 Minuten geschrieben wird; bei 429 pausiert der Watcher 30 Minuten, Playlists mit dreimal 404 (privat) einen Tag. Der erste Abruf eines Feeds ist nur Grundstand. Eine unbekannte Video-ID wird „ausstehend“: Liegt sie noch nicht direkt unter einem Ordner des Kanals, verwirft der Watcher den Playlist-Cache (`InvalidateCacheContaining`) und füllt nur diese Ordner über `FillFolderDirectAsync` (Kanalwurzel nur, wenn sie keine Unterordner hat). Läuft gerade ein Kanalscan, bleibt es beim Verwerfen. Nach sechs erfolglosen Füllversuchen wird die ID aufgegeben. Shorts fallen vorher heraus: Sind Shorts ausgeschaltet, prüft der Watcher neue IDs vor dem Füllen über `IsShortByUrlProbeAsync` (`/shorts/<id>`, keine Quota, einen Tag gecacht) und füllt für reine Shorts gar nicht; bleibt eine ID nach einer Füllung unsichtbar, ist ein Short und hat der Kanal einen Videos-, aber keinen Shorts-Ordner, wird sie ebenfalls verworfen. Eine unklare Antwort lässt die ID ausstehend. Eigene Füllungen setzen `ChannelRefreshInvoker.WatcherFill`, damit sie nicht als Kanalscan zählen. Stand: `youtube-upload-watch.json` im Emby-Datenordner.

## Alter Playerpfad: Resume und Untertitel

Der folgende Abschnitt beschreibt den weiterhin vorhandenen, bei deaktiviertem Direktmodus verwendeten YouTube-Playerpfad. Er ist keine zusätzliche Resume- oder Subtitle-Schicht auf der nativen Direktwiedergabe.

PlaybackInfo erfasst die explizite Startposition vor den Session-Ereignissen. `PluginEntryPoint` verarbeitet Start/Fortschritt/Stop, schützt Resume-Checkpoints und verwaltet zeitlich begrenzte Seek-Zustände. [YouTubeSessionCommandRouter](../YouTubeSessionCommandRouter.cs) prüft Session, Benutzer, Item und einen passenden aktiven Transport; nur eine eindeutig zugeordnete native Bridge ist zulässig. Die genaue PlaySession-/Generationszuordnung sichern `PluginEntryPoint` beziehungsweise `YouTubeCaptionOffGuard` zusätzlich ab. Eine spätere Änderung muss alte Ereignisse und einen inzwischen gewechselten Titel getrennt behandeln. Ein manueller nativer Seek ist nicht durchgehend zuverlässig erkennbar: Ein gewöhnliches `TimeUpdate` unterscheidet Benutzeraktionen nicht sicher von automatischen Sprüngen, und die verwendete SDK-Oberfläche stellt kein allgemeines `SeekPositionTicks`-Signal bereit.

Web/iframe und native Apps sind unterschiedliche Implementierungen. Der Dashboard-Interceptor verändert ausgewählte Originalressourcen zur Antwortzeit. Den Web-Ordner liest er aus `DashboardUIPath` (4.10); in 4.11 fehlt dieser Name, dann gilt ein String-Member des Dienstes mit `app.js` und `index.html` oder `dashboard-ui` neben den Server-Dateien. Seine String-Muster müssen gegen die wirklich verwendeten Emby-Bundles getestet werden; ein erfolgreicher C#-Build beweist keinen passenden JavaScript-Patch. Der Cache-Token `ytplugin=` steht nur an den Player-Importen in `app.js`. `playbackmanager.js` darf keinen bekommen: Andere Module laden es ohne Token, und der Browser führt dann zwei Playback-Manager. Die aktuelle und die ältere Signatur des Web-Subtitle-Setters besitzen getrennte Patchpfade. `PlayerPatchHelpers` und `IframeTeardownHelper` sind JavaScript in C#-Konstanten und werden zusätzlich mit Acorn erfasst; auch das vollständige Legacy-Helfermuster wird als Payload indexiert. Andere Replacement-Strings sind oft nur Fragmente fremder Bundles; die Karte ordnet sie ihren C#-Patchmethoden zu, statt einen nicht vorhandenen vollständigen Bundle-Quelltext zu erfinden.

[YouTubeEmbed.html](../YouTubeEmbed.html) besitzt den Player und den gleichursprünglichen Nachrichtenkanal zum Parent, einschließlich Status, Autoplay-Behandlung und Aufräumen. [YouTubeCaptionOffGuard](../YouTubeCaptionOffGuard.cs) sendet playerbezogene native Befehle, ändert aber keine Benutzerpräferenz. Ein erfolgreicher Send ist kein Nachweis ausgeschalteter sichtbarer Untertitel. [YouTubeCaptionMetadata.cs](../YouTubeCaptionMetadata.cs) ist ausdrücklich vom Build ausgeschlossen; ihre Existenz bedeutet keine aktive Caption-Track-Unterstützung.

## Home, Bilder und Wartungsreste

[YouTubeHomeSectionManager](../YouTubeHomeSectionManager.cs) erzeugt optionale kanalbezogene Startseitenzeilen je Benutzer. Er prüft sichtbare/materialisierte Kanalwurzeln, verwendet eigene IDs und entdeckt schreibende APIs zur Laufzeit. Welche Zeilen er je Benutzer angelegt hat, steht in `youtube-home-rows.json` im Datenordner. Fehlt eine davon in der Startseite, hat der Benutzer sie entfernt; sie kommt erst wieder, wenn die Option aus- und wieder eingeschaltet wurde. Migrationen für alte Aggregate und Filter besitzen Sicherungs-/Besitzdaten. Eine fehlende Runtime-Funktion oder vorübergehend nicht materialisierte Wurzel ist kein Auftrag, fremde Benutzerzeilen zu entfernen.

Vorschaubilder und Ordner-Icons lädt nicht Emby, sondern das Plugin: [YouTubeLazyImage](../YouTubeLazyImage.cs) ersetzt in `GetChannelItems` jede Bild-URL durch den Lazy-Pfad `emby://youtubeplugin-thumb` und legt die echte URL als Provider-ID `YouTubeThumb` (base64url) am Item ab; der Bildpfad selbst kann sie nicht tragen, weil `|` und `*` in Embys Bildspalte Trenner sind. Fragt ein Client das Bild an, ruft Emby den `ILazyImageProvider` des Plugins, der es mit dem IPv4-zuerst-Client holt (Embys eigener Abruf hat diesen Rückfall nicht; bei IPv6-Schwarzloch blieb die Bibliothek auf Emby 4.11 bildlos). Fehlschläge werfen bewusst `IOException` (Emby löscht das Bild dann nicht), werden gedrosselt protokolliert und je Item für eine Sperrzeit nicht wiederholt. Items älterer Versionen mit Klartext-URL stellt eine einmalige Migration um (Marker im Plugin-Cache). [YouTubeImageProvider](../YouTubeImageProvider.cs) identifiziert Plugin-Videos über die Kombination aus Watch-Pfad, Provider-ID und ExternalId; andere YouTube-Trailer sind nicht automatisch Pluginbesitz. Der [Episode-Provider](../YouTubeEpisodeMetadataProvider.cs) und ItemUpdated-Hooks ergänzen die Bildwiederherstellung. [YouTubeSortNameRepairer](../YouTubeSortNameRepairer.cs) hält die Sortierung über eine deduplizierte, scanbewusste Warteschlange aktuell. `LogPublic` schreibt in Embys Serverprotokoll (Logger `YouTube` über `ILogManager`, damit ein einzelnes Log für die Fehlersuche reicht) und zusätzlich über [PluginFileLog](../PluginFileLog.cs) in ein begrenzt rotierendes Diagnoseprotokoll. Für Bilder gibt es dort drei Belege: fehlende Bildquellen je übergebenem Ordner, an Emby ausgelieferte Vorschaubilder und einmal je Start den Bildbestand aller YouTube-Items. [YouTubeImageDiagnostics](../YouTubeImageDiagnostics.cs) prüft nur lesend am DTO-Ausgang, ob YouTube-Videos mit Bild-Tag den Server verlassen (ohne Tag fragt der Web-Client kein Bild an und zeigt eine leere Karte), und nennt einmal die Bild-Enhancer (Overlay-Plugins), die sich auf YouTube-Videos setzen. Listenabfragen laden Items ohne Provider-IDs und oft ohne ExternalId; erkannt wird deshalb über den Watch-Pfad.

[YouTubePluginUpdater](../YouTubePluginUpdater.cs) fragt einmal täglich (erstmals zwei Minuten nach dem Start) `releases/latest` dieses Repositorys ab. Entwürfe und Vorabversionen zählen nicht. Für jede neue Version entsteht genau ein Eintrag im Emby-Aktivitätsprotokoll (Marker `youtube-update-announced.txt` im Datenordner). Die Einstellungsseite fragt `GET /YouTubePlugin/Update/Status` (nur Admins) und zeigt dann die Update-Karte. `POST /YouTubePlugin/Update/Install` lädt `Emby.YouTubePlugin.dll` neben die Plugin-Datei (`.download`) und prüft Größe, den SHA-256-Wert, den GitHub für das Asset angibt, sowie Assembly-Name und Version. Erst danach ersetzt es die Datei. Lässt Windows das Überschreiben nicht zu, wird die alte Datei nach `.replaced` umbenannt und beim nächsten Start gelöscht. Danach meldet es Emby nur einen ausstehenden Neustart (`NotifyPendingRestart`). Den Neustart löst der Admin aus. Die Seite nennt vorher die Zahl laufender Wiedergaben. Ohne SHA-256-Angabe am Asset bleibt nur das Update von Hand. Geprüft ist der Ablauf auf Emby 4.10.3 unter Linux/Docker, nicht auf Windows oder macOS.

`ResetCrossFolderSeen()` ist nur noch ein leerer Kompatibilitätsaufruf. `HideShorts` hingegen ist weiterhin relevante Alt-Konfiguration mit Migration. Die Anleitungsbilder liefert [GuideImageService](../GuideImageService.cs) ohne Anmeldung aus (`<img>` sendet kein Token; es sind nur eingebettete PNG-Ressourcen). `Configuration/guide/step6.png` bleibt durch den Resource-Glob eingebettet, obwohl die aktuelle Guide-Seite den Dateinamen nicht referenziert. Dokumentations-Screenshots sind keine eingebetteten Pluginressourcen; `thumb.png` ist eingebettet und wird daneben ins Build-Output kopiert.

## Wo anfangen, wenn …

| Änderung | Zuerst ansehen | Gemeinsam prüfen |
|---|---|---|
| Neues Setting | Konfigurationsklasse, DTO, HTML/JS | Normalisierung, Hash, Roundtrip, Refresh |
| Ordnerstruktur | Folders, GetChannelItems | IDs, DataVersion, Home, Refreshtiefe |
| Metadaten/Stats/Filter | Mapping, Enrichment | Cachealter, Playability, Shorts/live |
| Resume | PlaybackIntentInterceptor, EntryPoint | Identität, Router, Checkpoints, späte Ereignisse |
| Native Qualität/Seek | Channel.DirectPlayback, DirectManifest | Geräteeigenschaften, getrennte Audioeingänge, genaue Runtime-Signatur, tatsächliche FFmpeg-Ausgabe |
| Native Untertitel | DirectSubtitles, SubtitleDelivery, DirectHttp | Stabiler Trackindex, Caption-Eingang neben Audio, native Renderplanung, tatsächliche Bildpixel und Cuezeit, Auswahl/Aus, aktive Cachedateien |
| Medienauflösung | StreamResolver, ManagedResolver, ManagedHttp, DirectHttp | Gemeinsame Auflösungen, Abbruch, signierte URL-Laufzeit, Netzwerkfamilie, begrenzte Warteschlange und Ablehnungspausen |
| HTTPS-Teilabrufe/403 | DirectRangeProxy, DirectHttp | Registrierte Loopback-Quellen, exakte Bytebereiche, Format-/Größenidentität bei Erneuerung, Abbruch und Speichergrenzen |
| Webplayer/Caption-UI | Dashboard-Interceptor, Embed | Aktuelle und ältere Bundle-Formen, Nicht-YouTube-Fälle |
| Native Caption-Policy | CaptionOffGuard | Tatsächliche Client-Unterstützung, keine Preference-Schreibvorgänge |
| Cache/Requests | YouTubeApi, HttpClientFactory, QuotaTracker | Abbruch, Coalescing, Invalidierung, Versuche zählen |
| Home-Zeilen | HomeSectionManager | Besitz-IDs, Runtime-Capability, Backups |
| Bild/Sortierung | Provider, Repairer, EntryPoint | Pluginidentität, Scan-/Schreibkoordination |
