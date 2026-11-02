# hmt-plugin-homeassistant: Home Assistant auf dem TV

Plugin für den hack-my-tizen-Server (Repository **hack-my-tizen-server**, Schnittstellen in `docs/ARCHITECTURE.md`
dort). Es hält eine WebSocket-Verbindung zu Home Assistant und zeigt Ereignisse im Overlay des Servers oben rechts.

- **Benachrichtigungen:** Frei konfigurierbare Regeln (Zustandswechsel, Attribut wie `last_triggered`, Ereignis,
  Termin wie Müllabfuhr) erzeugen Infokarten mit Symbol, Titel und Text (`{state}`, `{value}`, `{attr:name}`).
  Bearbeiten, importieren und exportieren lassen sich die Regeln als JSON auf der Setup-Seite.
- **Klingel:** zeigt das Kamerabild als MJPEG-Livebild über go2rtc. Ein „… stopp“ an den Sprachassistenten blendet
  es aus.
- **Geheimnisse:** HA-Token und go2rtc-Passwort liegen im Secret-Broker des Servers. Das Plugin voice bekommt das
  HA-Token darüber freigegeben.

## Aufbau

| Pfad | Inhalt |
|---|---|
| `plugin.json` | Manifest: Prozess, Einstellungen, Geheimnisse, Testaktionen |
| `src/bridge/Bridge.cs` | Verbindung zu HA, Klingel, Anbindung an den Server |
| `src/bridge/Rules.cs` | Regel-Auswertung (mit Selbsttest `--selftest`) |
| `sdk/` | Submodul **hmt-sdk** (Plugin-Client, Bau- und Signierwerkzeuge, Commit-Schutz) |

Die eigenen Regeln liegen privat in `private/homeassistant-rules.json` des Arbeitsordners und werden über die
Setup-Seite importiert.

## go2rtc für das Klingelbild

Im go2rtc-Add-on von Home Assistant (Beispiel):

```yaml
streams:
  haustuer: rtsp://<Kamera-IP>:7447/<Alias>
  haustuer_tv: ffmpeg:rtsp://<Kamera-IP>:7447/<Alias>#video=mjpeg#width=640
api:
  username: tv
  password: <im Secret-Broker als go2rtc_password>
  allow_paths: [/api/stream.mjpeg]
rtsp:
  listen: "127.0.0.1:8554"
```

In den Plugin-Einstellungen dann `doorbell_mjpeg` auf `http://<HA-IP>:1984/api/stream.mjpeg?src=haustuer_tv`.

## Abhängigkeiten

- **hmt-sdk** als Submodul `sdk/` (Plugin-Client, Bau- und Signierwerkzeuge).
- **Zur Laufzeit:**
  - hack-my-tizen-server (API 1, mit Overlay-Kern für Karten und Klingelbild);
  - Home Assistant mit einem langlebigen Zugriffstoken (im Secret-Broker als `token`);
  - optional go2rtc für das Livebild.

## Voraussetzungen zum Bauen

- Linux x64, **Python 3** mit `cryptography`, **Node.js** (Paketprüfung).
- **.NET SDK** (getestet 8.0.427) unter `local/toolchain/dotnet/` oder im PATH, NuGet-Cache unter `local/nuget/` mit den
  .NET-3.1-Referenzpaketen; der Bau läuft offline (`sdk/config/NuGet.offline.config`).
- **Arbeitsordner** mit `private/`, `local/` und `dist/` (README von hmt-sdk).
- **Plugin-Signierschlüssel** `private/signing/plugin-signing.pem`, einmalig mit
  `python3 sdk/tools/build_plugin.py --init-key` angelegt. Der Server muss mit dem passenden öffentlichen Schlüssel
  gebaut sein, sonst lehnt er das Paket ab.
- Für die Paketprüfung beim Bau: `hack-my-tizen-server` im Arbeitsordner daneben (sonst `SKIP verify`).

## Bauen und testen

```sh
git submodule update --init
python3 sdk/tools/git_guard.py --install   # Commit-Schutz
make build    # local/plugins/homeassistant-<version>.hmtp
make test     # Regel-Selbsttest der gebauten Bridge
```

Installiert wird das Paket auf `http://<TV-IP>:8097/hmt` (Tab „Kern“ → Plugin installieren); danach dort
HA-Adresse und Token eintragen. Alle Eingriffe am TV nur nach den Regeln in `AGENTS.md`.

## Lizenz

**MIT** (`LICENSE`). Das eingebundene hmt-sdk steht ebenfalls unter MIT. Das Plugin-Paket enthält beide Lizenztexte
(`LICENSE`, `LICENSE-hmt-sdk`).
