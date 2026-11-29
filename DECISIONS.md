# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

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
