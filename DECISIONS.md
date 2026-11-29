# Entscheidungen

Neueste oben. Jeder Eintrag nennt die Begründung und die verworfenen Alternativen.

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
