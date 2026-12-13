# ZS02-B – Offline-Zustandslogik

.NET 10, ausschließlich IPv4-Loopback. Keine Zoom-Anbindung, keine echten Teilnehmerdaten, kein LAN-Zugriff. Pin auf Bildschirm 2 wird lediglich im Speicher simuliert. Kamera-aus-Teilnehmer sind nicht pinnbar. Die Oberfläche kann diesen Bereich ausblenden.

Start aus dem Repository: `dotnet run --project src/Zoom.Simulator --no-launch-profile`

Browser: http://127.0.0.1:5187/ . Beenden mit Strg+C. Selbsttests: `dotnet run --project src/Zoom.Simulator --no-launch-profile -- --self-test`.

Zusatz: Testpersonen koennen Kamera umschalten oder das Meeting verlassen/wieder beitreten. Kamera aus oder Verlassen loest den simulierten Pin. Browser aktualisieren ihren Zustand regelmaessig. Keine realen Teilnehmerdaten.

Offen: visuelle Abnahme, echte Zoom-Teilnehmererfassung, Kamerastatus, Pin-Funktion, abgesicherter LAN-Zugriff.
