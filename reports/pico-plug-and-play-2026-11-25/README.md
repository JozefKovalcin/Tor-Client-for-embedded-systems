# PICO USB integration — 25. 11. 2026

| Kontrola | Výsledok | Dôkaz |
| --- | --- | --- |
| CDC-NCM na fyzickej doske | PASS | PICO-IMX6UL s PICO-PI Rev. B1, Linux TechNexion 6.12.20, Windows 11, pôvodný hub. Vstavaný `UsbNcm Host Device`, dva IPv6 link-local pingy s nulovou stratou, predvolená trasa dosky cez `eth0`. Dočasný gadget sa odpojil po teste. |
| Studený štart z jediného priameho USB kábla | PASS | Používateľ odstránil hub aj Micro-USB konzolu. PICO s existujúcim systémom obnovila Ethernet na pôvodnej DHCP adrese a odpovedala na 15 z 15 pingov. |
| Priamy USB dátový prenos, záťaž a suspend | BLOCKED | Dátový test CDC-NCM prebehol cez hub. Napájanie z priameho portu pri súbežnom prenose a uspatie PC zostávajú otvorené. |
| Agent a Manager | PASS | Go agent prešiel `go test -race` a ARMv7 buildom. PC sa fyzicky spároval po pripnutí TLS certifikátu. Opätovné pripojenie cez USB prečítalo 100 % bootstrap a verejnú v3 adresu cez agenta. |
| Tor sandbox na dodávateľskom Linuxe | FAIL | Archivovaný ARM musl Tor pri `Sandbox 1` skončil pri vytváraní pracovných vlákien. Pre oddelený transportný test sa použil dočasný RAM beh s `Sandbox 0`. Obrazy Yocto naďalej požadujú `Sandbox 1`. |
| Doska ↔ lokálny Tor, dočasný RAM test | PASS | Fyzická PICO a samostatná inštancia natívneho Toru na Windows sa spojili cez verejný v3 Onion Service. Test overil odtlačky Peers, presný text a potvrdenia doručenia v oboch smeroch. Predchádzajúce pokusy skončili SOCKS odmietnutím alebo časovým limitom. Opakované doručenie po výpadku, GUI a trvalý stav na novom obraze ostávajú otvorené. |
| Predkompilovaný Manager a CLI | PASS | Archívy Windows 11 x64 a Linux x64 obsahujú .NET runtime, GUI a CLI. CLI prešlo spustením z každého archívu na Windows a Ubuntu vo WSL. `device status` z Windows archívu prečítal z fyzickej dosky 100 % bootstrap a v3 adresu. Natívne Ubuntu USB nebolo dostupné. |
| Projektová kontrola | PASS | `python scripts/check.py` na Windows vykonal 199 testov vrátane 10 preskočených. `python3 scripts/check_buildroot.py` v Ubuntu WSL načítal všetkých 15 konfigurácií a skončil s kódom 0. Hostiteľské zostavenia GUI a CLI boli bez varovaní a chýb. |
| Druhá doska | Mimo rozsahu | Používateľ zúžil akceptáciu na jednu PICO a kompatibilný lokálny Tor. |
| Fyzický eMMC obraz, porovnanie a deväť online skúšok | BLOCKED | Vyžaduje hotové obrazy, overený boot, obnovu a fyzické testy. Veľkosť obrazov, RAM, latencia a priepustnosť produktu sú `null`. |
| Deväť kontrol na existujúcom Linuxe z RAM | FAIL | V oboch pokusoch prešli `security_config`, `tor_config`, `tor_startup` a `socks5`. `public_bootstrap` pri súbežnom štarte dvoch Tor procesov skončil časovým limitom spojenia s lokálnym control portom. `onion_v3`, `two_node`, `bidirectional_integrity` a `reconnection` boli BLOCKED. |

V skúške sa používal identifikátor `1209:0001`, ktorý je určený výlučne
na súkromné testovanie. Prenositeľný obraz vyžaduje oprávnený VID/PID.
[Podmienky testovacieho identifikátora](https://pid.codes/1209/0001/)

## Archívy klienta

| Archív | Bajty | SHA-256 |
| --- | ---: | --- |
| `TorManager-PICO-win-x64.zip` | 78 431 061 | `97509ccfb09c8f85f87e23084e0bdc1d9b3510739dfeeedba37e4fc54cc4e1d2` |
| `TorManager-PICO-linux-x64.tar.gz` | 46 083 331 | `6ab2b95a0bcbc8d1a8d60c98273a859c61e4cd7c8f55e7cbe3de7b1a933821a6` |

## Vstupy Yocto

Yocto Wrynose s TechNexion 2026Q4 bol synchronizovaný z pripnutého manifestu
`b83d512b2101631cc86e91f53cffea50957b8b41`. SHA-256 manifestu a revízie
bootloadera, jadra a BSP sú v [zámku zdrojov](../../config/pico-bsp.lock.json).
BitBake rozpoznal oba ciele a spustil kompiláciu pod neprivilegovaným
účtom v súborovom systéme Ubuntu WSL. Obnova, nový boot a zápis na eMMC
ostávajú otvorené. Pôvodný systém na eMMC sa pri RAM testoch nemenil.
Fyzická doska spúšťa súčasný systém z `/dev/mmcblk0p2` na ext4. Na oddiele
`mmcblk0p1` je bootovací FAT. Kandidáti Yocto používajú spoločný headless
základ a `baseline` k nemu pridáva sieťové diagnostické nástroje.
Pripnutý zdrojový DTS deklaruje PICO-IMX6UL s QCA a základnou doskou PI.
Kompatibilitu zostaveného DTB s revíziou B1 musí potvrdiť fyzický boot.
