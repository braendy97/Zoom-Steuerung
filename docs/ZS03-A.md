# ZS03-A – abgesicherte WPF-Netzwerksteuerung (Simulationsmodus)

Ausgangscommit f4772bd8b761dafd3c428116af4caa7d6092c651: 51/51 Tests bestanden; visuelle WPF-Freigabe vom Nutzer erteilt. Kandidat noch nicht unter Windows kompiliert oder ausgeführt.

## Architektur

WPF bleibt einzige weiterentwickelte Bedienoberfläche. Ohne `--lan-config=...` bleibt der vorhandene Simulator auf IPv4-Loopback gebunden. Mit expliziter LAN-Konfiguration bindet der Server an genau eine private IPv4-Adresse (oder Loopback für Tests); ausschließlich HTTPS mit TLS 1.2/1.3. Kein Web-Frontend und keine alten Simulations-Mutationsrouten im LAN-Modus. Zustandsabfragen und Pin/Entpin benötigen einen kryptografisch zufällig erzeugten 256-Bit-Schlüssel. Der WPF-Client verifiziert den fest hinterlegten SHA256-Zertifikatsfingerabdruck und die Gültigkeitsdauer, ohne allgemeines Vertrauen in selbstsignierte Zertifikate. Keine Weiterleitungen und kein Proxy. Versions- und Sitzungs-ID-Prüfung verhindert veraltete Befehle, auch über einen Neustart hinweg. Bei Kommunikationsfehlern bleiben die Bedienelemente gesperrt, bis eine gültige Antwort eintrifft.

## Lokale Konfiguration – noch nicht für das Saalnetz eingerichtet

Lokale Dateien ausschließlich unter `%LOCALAPPDATA%/Zoom-Steuerung/Security/`, nicht in Drive/Git, nicht in Ergebnisprotokollen. JSON-Felder: `Address` (private IPv4-Adresse des Servers), `Token` (64 zufällige Hexzeichen), `CertificateSha256` (64 Hexzeichen). Nur Serverdatei zusätzlich `CertificatePath` (lokaler PFX-Pfad) und `CertificatePassword`. Zugangsdaten müssen lokal generiert und über einen vertrauenswürdigen Weg auf den Bedien-PC übertragen werden; private Schlüssel verbleiben auf dem Server. Lokale Dateiberechtigungen und Firewall-Restriktion auf den Bedien-PC sind vor echter LAN-Freigabe einzurichten. Keine Portweiterleitung. Bei Änderung von Schlüssel oder Zertifikat alle Clients neu konfigurieren. Der Fingerabdruck wird außerhalb der ersten Netzwerkverbindung geprüft/übertragen.

Startparameter später: `--server --port=5187 --backend=<lokaler Simulator-DLL-Pfad> --lan-config=<lokaler Server-JSON-Pfad>` bzw. `--client --port=5187 --lan-config=<lokaler Client-JSON-Pfad>`. Die Freigabe und Einrichtung am Zoom-Laptop stehen aus. Keine echte Zoom-Anbindung; nur Testpersonen. Kein Firewall-Eingriff durch diesen Entwicklungsstand.

## Abnahme

51 bisherige Regressionstests plus 10 LAN-Modelltests, 8 HTTPS-Sicherheitstests auf Loopback und 4 WPF-HTTPS-Clienttests vorgesehen. Temporäre Testzertifikate/Schlüssel werden nur lokal erzeugt und nach den Tests entfernt. Echte Verbindung über zwei PCs, Firewall, Provisionierung und Zoom-Live-Integration bleiben offen.
