# Tor Manager Run Only na Windows a Linuxe

Vývoj prebiehal na `codex/linux-run-only` od `5bf3c90`. Linux x86_64
podporuje **Real Offline**, **Real Online** a **Peers**. Manager overí
pribalený Tor 0.4.9.14 podľa SHA-256, spustí vlastný proces, autentifikuje
ovládanie cez SAFECOOKIE a kontroluje, že lokálne TCP listenery a spojenia
patria sledovanému procesu Tor. Linuxová TLS identita, onion kľúč a stav
doručovania ostávajú v súkromnom profile koncového bodu. Kľúč AES-GCM je
uložený v tom istom profile s oprávneniami iba pre jeho vlastníka. Prístup
k celému profilu zahŕňa aj prístup k tomuto kľúču.

## Vykonané skúšky

| Skúška | Stav | Pozorovanie |
| --- | --- | --- |
| `scripts/check.py` na Windows x64 | PASS | 189 úspešných, 10 SKIPPED zo 199 na zdroji `6eb4105`. |
| `scripts/check.py` na Ubuntu 24.04 x86_64 vo WSL | PASS | 196 úspešných, 3 SKIPPED zo 199 na zdroji `6eb4105`. Natívna Linux cesta bez medzier. |
| Štart rozbalených balíkov `client.3` | PASS | Windows načítal `hostfxr.dll`, `hostpolicy.dll` a `coreclr.dll` zo ZIP-u. Linux Manager štartoval pod Xvfb s .NET 11. |
| Natívne offline Tor procesy z balíkov `client.3` | PASS | Windows SAFECOOKIE, opakovaný štart, neočakávaný exit, odchod vlastníka a obnovenie runtime. Linux dva štarty a riadené zastavenia s kódom 0. |
| Linux profil a doručovanie | PASS | Trvalé párovanie, revokácia, obnova identity z chránenej kópie, potvrdenia, deduplikácia po reštarte, TTL a odmietnutie poškodenej uloženej informácie. |
| Prvá verejná skúška služieb | FAIL | Linux overil úvodný prenos. Po reštarte Linux host pri čakaní na autentifikovaný záverečný rámec dostal `EndOfStreamException`. Windows už overil správu v oboch smeroch a ukončil svoj Tor. |
| Opakovaná verejná skúška služieb | PASS | Fixture v `4daa1a5` drží klientsky Tor až do potvrdenia hosta. Obe strany overili SAFECOOKIE, 100 % bootstrap a vlastníctvo SOCKS. Host potvrdil `HS_DESC UPLOADED` pred aj po reštarte. Každé kolo potvrdilo vzájomné TLS, zhodu dvoch 4 097-bajtových správ, autentifikovaný záverečný rámec a riadené ukončenie. Windows prvý pokus o druhé kolo opakoval po odpovedi SOCKS5 `0x01`. |
| Verejná výmena medzi oboma GUI `client.2` | PASS | Natívny Windows a Ubuntu 24.04 cez WSLg na jednom počítači. Po vytvorení a výmene testovacích TLS fingerprintov hostil Linux uloženú Onion Service v3. Obe GUI zobrazili presný prijatý text aj ACK pre vlastnú správu. |
| Verejná výmena medzi GUI po reštarte Linux Toru | PASS | Tlačidlo **Restart Tor** zmenilo Linux PID 461 na 554. GUI obnovilo tú istú onion adresu. Windows ponechal PID 29052 a spojenie obnovil bez nového párovania či ručného resetu. Dve nové správy sa zhodovali a oba odosielatelia dostali ACK. Denníky oboch GUI zachytili exit 0 pre všetky tri spustenia Toru. |
| Deväť povinných online skúšok finálnych balíkov na čistých systémoch | SKIPPED | Uvedené verejné skúšky pokrývajú interoperabilitu Managera. Čisté hostiteľské systémy na tento beh neboli dostupné. |
| Samostatná fyzická doska a Yocto | SKIPPED | V tomto behu sa fyzický cieľ nepoužil. |

Presné texty v GUI boli `Windows to Linux GUI check 61119-A`,
`Linux to Windows GUI check 61119-B`, `Windows to Linux GUI after restart 61119-C`
a `Linux to Windows GUI after restart 61119-D`. Každý text bol zobrazený
pod **Incoming · Received** na prijímajúcej strane. Odosielajúca strana
zobrazila zodpovedajúci stav **Outgoing · Acknowledged**.

Prvý neúspešný beh a opakovanie sú uložené pod ignorovaným
`build/cross-5a77872dfe024637a7902a1cb03c7589/` a `build/cross-1795105617597/`
v pracovnej kópii `linux-run-only`. Aplikačný test je v
[PublicCrossPlatform.cs](../../desktop/tests/Tor.Peer.Tests/PublicCrossPlatform.cs).
Znovu ho spúšťajte s oddelenými profilmi, prázdnym spoločným adresárom
pre krátke koordinačné markery a výslovným povolením pre verejný Tor.

## Vývojové balíky

Balíky `client.3` v ignorovanom `build/linux-runtime-release/` pracovnej
kópie `linux-run-only` boli vytvorené zo zdroja `6eb4105ff9b81f4570dc10b7251f38b7d210b0e7`.
Po skúške `client.2` sa zmenil jeden text na dashboarde, ktorý na Linuxe
nesprávne uvádzal Windows. Prenosový kód a pribalené Tor binárky sú zhodné.
Windows ZIP má 321 položiek vrátane inventára. Linux archív obsahuje
pribalený Tor a sprievodné licencie a používa .NET 11 z hostiteľa.

| Balík | Bajty | SHA-256 |
| --- | ---: | --- |
| `TorManager-win-x64-0.1.0-dev.20261119.client.3.zip` | 55 446 314 | `0c0b6fd13d151a30afbf88ae08fbb3c4afba2fcb1afbb0033c1e0ec82713e3cc` |
| `TorManager-linux-x64-0.1.0-dev.20261119.client.3.tar.gz` | 13 965 771 | `455bd30ad65892eab70f66005dc19e380b342692ac86cd01da7a9a0f9996f6ac` |

Windows Tor má SHA-256
`3a65024937320fb53a76615273d9cdf7718d9cf90855081dab4b73ae52d2c7f9`.
Linux Tor má SHA-256
`6c4c0f0d85e3b8802c97c79f3ee55a0332802ceb8890103f07cd2035e771a886`.
Prepínač `--tor-package` na Linuxe môže vybrať kópiu presne tohto overeného
ELF. Aktivácia ďalej skompilovaných Linux buildov potrebuje samostatný
overovací postup.
