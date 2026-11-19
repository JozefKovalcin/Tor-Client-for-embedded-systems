# PolicyKit a redesign Tor Managera

## Skutočný grafický dialóg PolicyKit

Skúška použila oddelenú WSL2 inštanciu `TorManager-PolicyKit` z oficiálneho
Ubuntu 24.04.5 x64 obrazu so SHA-256
`bb415d824822c4b878125729af451a5d18fb13d1cf5cbed9a7393ad64ac6039e`.
`pkexec` a `polkitd` boli vo verzii `124-2ubuntu1.24.04.4` a MATE agent
vo verzii `1.26.1-4build3`. Pôvodné WSL distribúcie slúžili na čítanie
a zostavenie, testovacie balíky boli doinštalované iba do novej inštancie.
[Oficiálny WSL katalóg](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json)
· [Ubuntu dokumentácia PolicyKit](https://manpages.ubuntu.com/manpages/noble/man8/polkit.8.html)
· [Ubuntu balík MATE agenta](https://packages.ubuntu.com/noble/mate-polkit)

- **PASS** Bez agenta vrátil skutočný `pkexec` kód 127 a worker
  oznámil `BLOCKED`. Pôvodný neinteraktívny WSL proces neposkytol
  registrovateľnú reláciu logind. Skúška s agentom použila spoločnú PAM
  reláciu cez `systemd-run --property=PAMName=login` a session D-Bus.
- **PASS** V Manageri `client.3` sa pripravil plán pre jediný lokálny
  balík `gperf:amd64=3.1-1build1`, overený podľa zdrojového hashu. Po
  potvrdení plánu sa zobrazilo samostatné okno MATE **Authenticate**.
  Uvádzalo `/usr/bin/apt-get`, presnú verziu gperf a požiadavku na správcu.
- **PASS** Po neúspešnej autentifikácii Manager zobrazil `BLOCKED`,
  `exit 127` a `dependencies rescanned`. `apt-get --simulate` ďalej
  navrhoval inštaláciu gperf. SHA-256 `/var/lib/dpkg/status` bolo pred
  skúškou aj po nej `13abca23c15e3df7f32441ffb39b88e867ed01cbd9d2b3426c7d4c9f2460f3ca`.
- **SKIPPED** Úspešná autentifikácia a samostatná grafická skúška
  návratového kódu 126. Mapovanie 126 na `CANCELLED` overuje existujúca
  automatická skúška. Predchádzajúci izolovaný APT test pokrýva úspešnú
  transakciu do oddeleného koreňa.

## Spoločný Avalonia redesign

Dashboard sleduje overenie lokálneho Toru, pripravenosť okruhu SOCKS5
a autentifikáciu peera ako tri samostatné kroky. Grafika a popisy sú
spoločné pre oba systémy. Navigácia aj hlavné akcie majú ikony, svetlá
a tmavá téma používajú rovnaké rozloženie. Demo má viditeľné označenie.
Bootstrap zobrazuje percento hlásené Torom. Developer pri aktívnej operácii
zobrazuje jej skutočnú fázu, neurčitý indikátor a dostupné zrušenie. Záznamy
úloh s počtom alebo objemom naďalej používajú merateľný priebeh.

- **PASS** Natívny Avalonia renderer na Ubuntu 24.04 vo WSL/Xvfb
  vykreslil Dashboard v tmavej téme pri 1240 × 860 a vo svetlej téme
  pri 820 × 580. Overila sa geometria ikon, vlastníkom spravovaný
  offline proces so SAFECOOKIE a fokusovateľné tlačidlo Stop.
- **PASS** Developer stránka bola vykreslená v pokoji a počas čítacej
  testovacej operácie s neurčitým progress barom. Fixture potvrdil, že po
  odovzdaní inštalácie systémovému správcovi ostáva výsledok zachovaný.
- **PASS** Na zdroji `db33a6f` prešlo `scripts/check.py` na Windows
  so 189 PASS a 10 SKIPPED a na Ubuntu 24.04 WSL so 196 PASS a 3 SKIPPED.
  Pribalené Tor runtime prešli offline štartom a ukončením so SAFECOOKIE.
  Finálny Linux archív spustil Manager v samostatnej relácii Xvfb.
- **SKIPPED** Interaktívna klávesová a vizuálna skúška v natívnom Windows
  okne. Nástroj ostal zastavený po Esc aj po opätovnom povolení.

## Vývojové archívy

Oba archívy `ui.2` používajú zdroj `db33a6f88d5fb0a1830762a72718693602e62749`
a existujúce overené Tor binárky. Windows ZIP obsahuje vlastný .NET runtime
a 321 inventarizovaných položiek vrátane manifestu. Linux používa .NET 11.

| Archív | Bajty | SHA-256 |
| --- | ---: | --- |
| `TorManager-win-x64-0.1.0-dev.20261119.ui.2.zip` | 55 451 460 | `4483093697dc11983156d2b8ed6f2d5b69b497ad9805e2374c956be947105b09` |
| `TorManager-linux-x64-0.1.0-dev.20261119.ui.2.tar.gz` | 13 971 729 | `80d129ff9027818c64d4ea08d71bfde711826c4b05538cf6d99858548a31c0a0` |
