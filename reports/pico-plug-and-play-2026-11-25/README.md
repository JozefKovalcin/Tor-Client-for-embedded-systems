# PICO USB integration — 25. 11. 2026

| Kontrola | Výsledok | Dôkaz |
| --- | --- | --- |
| CDC-NCM na fyzickej doske | PASS | PICO-IMX6UL s PICO-PI Rev. B1, Linux TechNexion 6.12.20, Windows 11, pôvodný hub. Vstavaný `UsbNcm Host Device`, dva IPv6 link-local pingy s nulovou stratou, predvolená trasa dosky cez `eth0`. Dočasný gadget sa odpojil po teste. |
| Studený štart z jediného priameho USB kábla | PASS | Používateľ odstránil hub aj Micro-USB konzolu. PICO s existujúcim systémom obnovila Ethernet na pôvodnej DHCP adrese a odpovedala na 15 z 15 pingov. |
| Priamy USB dátový prenos | PASS | Dňa 26. 11. prešiel CDC-NCM cez jediný priamy kábel. Windows načítal vstavaný ovládač, USB odpovedalo na 4 z 4 IPv6 pingov a Ethernet na 3 z 3. |
| Záťaž, suspend a prebudenie | BLOCKED | Krátka súbežná prevádzka prešla. Výkonnostné limity a suspend/resume ostávajú otvorené. |
| Agent a Manager | PASS | Go agent prešiel `go test -race` a ARMv7 buildom. PC sa fyzicky spároval po pripnutí TLS certifikátu. Opätovné pripojenie cez USB prečítalo 100 % bootstrap a verejnú v3 adresu cez agenta. |
| Tor sandbox na dodávateľskom Linuxe | FAIL | Archivovaný ARM musl Tor pri `Sandbox 1` skončil pri vytváraní pracovných vlákien. Pre oddelený transportný test sa použil dočasný RAM beh s `Sandbox 0`. Obrazy Yocto naďalej požadujú `Sandbox 1`. |
| Sandbox nového ARM Toru | FAIL | Pri pôvodnej politike `Sandbox 1` strace zachytil úspešné nasadenie seccomp a následný `EPERM` pri `futex_time64(FUTEX_WAIT_BITSET_PRIVATE, …)`. glibc 2.43 preto ukončil proces pred verejným bootstrapom. Úzka oprava povoľuje iba súkromné bitset čakanie s podporovanými hodinami. Fyzická skúška opravenej binárky ešte musí prejsť. |
| Doska ↔ lokálny Tor, dočasný RAM test | PASS | Fyzická PICO a samostatná inštancia natívneho Toru na Windows sa spojili cez verejný v3 Onion Service. Test overil odtlačky Peers, presný text a potvrdenia doručenia v oboch smeroch. Predchádzajúce pokusy skončili SOCKS odmietnutím alebo časovým limitom. Opakované doručenie po výpadku, GUI a trvalý stav na novom obraze ostávajú otvorené. |
| Predkompilovaný Manager a CLI | PASS | Archívy Windows 11 x64 a Linux x64 obsahujú .NET runtime, GUI a CLI. CLI prešlo spustením z každého archívu na Windows a Ubuntu vo WSL. `device status` z Windows archívu prečítal z fyzickej dosky 100 % bootstrap a v3 adresu. Natívne Ubuntu USB nebolo dostupné. |
| Windows GUI a doručenie správy | PASS | Finálny balík sa otvoril v režime dosky, zobrazil 100 % bootstrap z fyzickej PICO a odoslal skúšobnú správu cez Peers. Lokálny Windows Tor príjemcu overil presný text. V GUI sa po jeho ACK zobrazilo `Acknowledged`. Prvý pokus skončil s čakajúcou správou, keď vypršal čas dočasnej relácie. |
| Projektová kontrola | PASS | `python scripts/check.py` na Windows vykonal 199 testov vrátane 10 preskočených. `python3 scripts/check_buildroot.py` v Ubuntu WSL načítal všetkých 15 konfigurácií a skončil s kódom 0. Hostiteľské zostavenia GUI a CLI boli bez varovaní a chýb. |
| Druhá doska | Mimo rozsahu | Používateľ zúžil akceptáciu na jednu PICO a kompatibilný lokálny Tor. |
| Fyzický eMMC obraz, porovnanie a deväť online skúšok | BLOCKED | Vyžaduje hotové obrazy, overený boot, obnovu a fyzické testy. Veľkosť obrazov, RAM, latencia a priepustnosť produktu sú `null`. |
| Deväť kontrol na existujúcom Linuxe z RAM | FAIL | V oboch pokusoch prešli `security_config`, `tor_config`, `tor_startup` a `socks5`. `public_bootstrap` pri súbežnom štarte dvoch Tor procesov skončil časovým limitom spojenia s lokálnym control portom. `onion_v3`, `two_node`, `bidirectional_integrity` a `reconnection` boli BLOCKED. |
| Deväť kontrol nového Yocto ARM runtime z RAM | FAIL | Na pôvodnom jadre prešli rovnaké štyri kontroly. Oba procesy dosiahli 30 % bootstrap, potom vypršal limit lokálneho control portu. Štyri závislé kontroly boli BLOCKED. |
| Deväť kontrol referenčného Windows Toru | PASS | Nezmenená online súprava prešla všetkými deviatimi kontrolami vrátane obojstrannej integrity prenosu, reštartu a opätovného spojenia s rovnakou v3 identitou. |

V skúške sa používal identifikátor `1209:0001`, ktorý je určený výlučne
na súkromné testovanie. Prenositeľný obraz vyžaduje oprávnený VID/PID.
[Podmienky testovacieho identifikátora](https://pid.codes/1209/0001/)

## Archívy klienta

| Archív | Bajty | SHA-256 |
| --- | ---: | --- |
| `TorManager-PICO-win-x64.zip` | 78 431 113 | `f3bb40e3219dff40af1290594531a9a99d355812847be6bd64db3098b9072415` |
| `TorManager-PICO-linux-x64.tar.gz` | 46 083 366 | `20b551602095cdd15aa010691c1db148fcba7c98317598f0f34bb2789600305b` |

Archívy po úprave GUI majú overených 292 položiek pre Windows a 290 pre
Linux vrátane inventára SHA-256. Fyzický test CLI prebehol pred touto
úpravou GUI na Windows archíve `97509ccf…c4e1d2`.

## Vstupy Yocto

Yocto Wrynose s TechNexion 2026Q4 bol synchronizovaný z pripnutého manifestu
`b83d512b2101631cc86e91f53cffea50957b8b41`. SHA-256 manifestu a revízie
bootloadera, jadra a BSP sú v [zámku zdrojov](../../config/pico-bsp.lock.json).
BitBake rozpoznal oba ciele a spustil kompiláciu pod neprivilegovaným
účtom v súborovom systéme Ubuntu WSL. Obnova, nový boot a zápis na eMMC
ostávajú otvorené. Pôvodný systém na eMMC sa pri RAM testoch nemenil.
Fyzická doska spúšťa súčasný systém z `/dev/mmcblk0p2` na ext4. Na oddiele
`mmcblk0p1` je bootovací FAT. Kandidáti Yocto používajú spoločný headless
základ. `baseline` pridáva sieťové diagnostické nástroje a voliteľné
IPFire GeoIP dáta s licenciou CC BY-SA 4.0 z pripnutého Tor archívu.
Pripnutý zdrojový DTS deklaruje PICO-IMX6UL s QCA a základnou doskou PI.
Kompatibilitu zostaveného DTB s revíziou B1 musí potvrdiť fyzický boot.
Generický MX6ULL profil odporúča e-paper firmvér a dodávateľskú verziu
SDMA. Prvé zostavenie zastavila licenčná podmienka balíka `firmware-imx`.
Headless profil vynecháva e-paper, používa SDMA z pripnutého balíka
`linux-firmware-imx-sdma-imx6q` a odstraňuje balík WLAN s ConnManom.

## Kontrola po reštarte PC — 26. 11. 2026

PICO naďalej bežala s USB-C zapojeným priamo do PC a s Ethernetom.
`pico-imx6ul.local` sa ohlásil na novej DHCP adrese `192.168.68.118`.
MAC `82:6d:eb:a2:a1:97` sa zhodovala s predošlou skúškou a doska
odpovedala na 8 z 8 pingov. Pôvodná adresa `192.168.68.116` už patrila
inému zariadeniu. Identita aplikácie je viazaná na USB a TLS certifikát.

Pri prvom priamom teste dočasný agent začal počúvať, kým bola pevná
link-local adresa ešte nedostupná. Gadget teraz najprv aktivuje rozhranie
a pridá rezervovanú adresu bez čakania na DAD na izolovanom USB spoji.
Na priamom kábli nasledoval úspešný mTLS, zobrazenie 100 % bootstrapu v CLI
a presný text s potvrdeniami v oboch smeroch voči natívnemu Windows Toru.
Predkompilovaný CLI pri opakovanom teste pridal kontakt a poslal presný
text cez Tor dosky k lokálnemu Windows Toru. `Delivered.` nasledovalo po
ACK od príjemcu. Prvý pokus o odoslanie cez CLI túto kontrolu nesplnil.
Reštart dočasnej služby Tor zachoval tú istú `.onion` adresu v RAM. Boot
nového obrazu s trvalou eMMC identitou ešte neprebehol.

Porovnanie predvolených trás a DNS na pôvodnom rozhraní PC prešlo.
Windows pridal na nový NCM adaptér tri lokálne predvolené IPv6 DNS položky
`fec0:0:0:ffff::1` až `::3`. NCM nemal predvolenú trasu ani cestu k týmto
adresám. [Pozorovania IETF k Windows IPv6 DNS](https://www.rfc-editor.org/rfc/rfc6586.html)

BitBake kontrola po vyradení voliteľných balíkov vyriešila 4 638 úloh
pre oba ciele. Ide o dry run, kompilácia obrazov musí dobehnúť samostatne.
Na existujúcom boot oddiele má doska `imx6ul-pico-pi-qca.dtb` a
`baseboard=pi`. Recept na nový `uEnv.txt` vyžadoval explicitné prázdne
`DISPLAY_INFO` aj pri headless obraze.
Po tejto úprave prešlo generovanie `uEnv.txt` aj kompilácia U-Bootu.
Konfigurácia zostaveného jadra má zapnuté SquashFS, XZ a CDC-NCM.
Ďalší build zastavilo balenie voliteľného `expect`. Produkčné obrazy
nepridávajú Yocto ptest závislosti. Projektové online kontroly ostávajú
samostatnou povinnou podmienkou.
Tor pre ARM prešiel konfiguráciou aj kompiláciou. Viditeľný QA problém s
GeoIP súbormi rieši samostatný balík, ktorý sa pridáva iba do `baseline`.
Go agent sa stripuje v štandardnom kroku balenia BitBake.

## Odovzdanie pred limitom relácie

| Položka | Posledný uložený stav |
| --- | --- |
| Windows archív | `build/pico-release-win-x64-final/TorManager-PICO-win-x64.zip` v hlavnom pracovnom adresári. |
| Linux archív | `build/pico-release-linux-x64-final/TorManager-PICO-linux-x64.tar.gz` v hlavnom pracovnom adresári. |
| Aktívny BitBake | Ubuntu WSL, `/home/torbuild/pico-wrynose-b83d512`. Log `pico-image-build.log`, výstup `build-pico-385dbd181904fc3cd0be`. Posledná kontrola 2590 / 3875, proces bežal, WIC ešte nebol dostupný. |
| Sandbox | Pri predchádzajúcej binárke je doložený `EPERM` pre súkromné `futex_time64` čakanie. Oprava sedí na pripnutý zdroj bez fuzz a čaká na fyzický RAM test. |
| Fyzická kvalifikácia | Priamy USB-C a Windows GUI/CLI fungovali s dočasným Torom z RAM. Otvorené sú bezpečný boot a obnova, eMMC stav, úplná produktová online sada, výkonnostné porovnanie a natívne Ubuntu USB. |

Po pokračovaní najprv prečítať živý log. Na obnovenie z aktuálneho commitu
slúži `bash scripts/build_pico_yocto.sh /home/torbuild/pico-wrynose-b83d512`
pod účtom `torbuild` v Ubuntu. Build používa spoločnú cache a kontroluje
pripnuté vstupy pred výberom výstupného adresára.

## Wrynose obrazy a skúšobný boot — 26. 11. 2026

BitBake dokončil všetkých 3 875 úloh v natívnom adresári WSL
`build-pico-89d59516e640c704d575`. Log `pico-image-build-statx.log` a
výstupy v `build/pico-firmware-yocto-89d59516` obsahujú manifesty,
SBOM, obrazy aj kontrolné súčty. Pri prvom pokuse o balenie Wic odmietol
label pre SquashFS. Opravené obrazy majú SPL na offsete 1 KiB, prvý FAT
oddiel so `zImage`, `uEnv.txt`, `u-boot-dtb.img` a `imx6ul-pico-pi-qca.dtb`,
druhý read-only SquashFS/XZ a tretí ext4 `tor-state` s kapacitou 64 MiB.

| Obraz | WIC v bajtoch | SquashFS/XZ v bajtoch | Balíky |
| --- | ---: | ---: | ---: |
| `baseline` | 121 558 016 | 25 755 648 | 101 |
| `minimal` | 118 719 488 | 22 917 120 | 93 |

SHA-256 WIC `baseline` je `3cfbf4c7b8d19ec697a367f31874b10b737151d2d4b01a5b526311e4d55470aa`.
SHA-256 WIC `minimal` je `141cb8cd7c480f589c9fc5cd025311118d1576deca4bebdfc20f23bb22c994e8`.
Rozdiel inventára tvorí `ethtool`, `iputils` s jeho piatimi nástrojovými
balíkmi a `tor-pico-geoip`. Oba obrazy používajú headless konfiguráciu.

Na fyzickej PICO s vendor jadrom prešla inštalácia seccomp filtra a
verejný bootstrap 100 % v 36 s. `statx` povolili dva tvary čítania
základných metadát používané ARM glibc. Prvý SOCKS5 test po tomto
bootstrape zlyhal resetom spojenia. Kvalifikácia online sady a výkonu
sa tým neuzavrela.

Pokus o `kexec` skončil pred výpisom nového jadra. Po obnove napájania
sa pôvodný systém vrátil z `/dev/mmcblk0p2`. Vendor U-Boot rozpoznal
USB zariadenie, ale neposkytol rozhranie úložiska na čítanie FAT.
Pri dočasnej konfigurácii `eth1addr` fungoval TFTP. U-Boot spustil
jadro 6.18.37 a správne DTB. Prvý initramfs postrádal dynamický loader
na očakávanej ceste a bol opravený v izolovanej skúšobnej kópii.
Sériové logy sú `ram-boot-serial.log`, `ram-boot-usb-serial.log` a
`ram-boot-tftp-serial.log`. Zápis obrazu do eMMC sa nevykonal.

Po doplnení všetkých knižníc BusyBoxu prešiel skúšobný štart až do
Wrynose používateľského systému. `/dev/loop0` bol read-only SquashFS
vyňatý z presného minimal WIC. `/dev/loop1` bol zapisovateľný ext4 stav
vyňatý z toho istého WIC. Na fyzickej doske sa ukázali dve chyby obrazu.
Predvolené pravidlo networkd označilo `eth0` za nespravované. Tor odmietol
symbolický odkaz `/var/lib/tor` ako súkromný dátový adresár. Po dočasných
opravách v RAM prešli DHCP, predvolená trasa, synchronizácia času a Tor
bootstrap na 100 %. V /proc bol doložený seccomp filter a Windows sa
spároval s agentom cez CDC-NCM. Tor vytvoril `hostname` s režimom `0640`
a ponechal súkromný Onion Service kľúč s režimom `0600` na doske.

CLI počas tejto skúšky vedelo prečítať verejnú `.onion` adresu, ale
zobrazilo čakanie na bootstrap. Samostatná sonda pod skupinami agenta
reprodukovala neúspešný SAFECOOKIE aj reset SOCKS. `strace` doložil
odmietnuté `recv` na ARM. Oprava rozšírila existujúce i386 pravidlo aj na
ARM s podporou natívnych `recv` a `send`. Test úplnej komunikácie po tejto
oprave a meranie oboch finálnych obrazov zostávajú otvorené.

Evidencia je v `build/pico-firmware-yocto-89d59516` vrátane
`ram-boot-tftp-v3-serial.log`, `ram-network-probe.log`,
`ram-tor-prod-service-state-fixed.log` a `ram-control-syscall.log`.

## Fyzický prenos po oprave ARM soketov

`build-pico-8fe2acdac433733f042b` vytvoril nový baseline aj minimal.
Presný minimal WIC nabehol z RAM s produkčnými nastaveniami. DHCP,
Ethernet a synchronizácia času prešli. Cez USB CDC-NCM sa Windows
spároval a prečítal 100 % z lokálneho SAFECOOKIE rozhrania Toru.
Dvojica fyzická PICO a natívny Windows Tor preniesla presný text a ACK
v oboch smeroch. Predkompilované CLI pridalo kontakt a prijalo ACK
po doručení vlastného testovacieho textu. Reštart služby zmenil PID
Tor procesu a zachoval kontrolný súčet verejného onion hostname.

| Obraz | WIC v bajtoch | SHA-256 WIC |
| --- | ---: | --- |
| `baseline` | 119 237 632 | `c324be192ec900a566b207776e33eefe0dcee9c8008442c8f8f9667f72e0eb45` |
| `minimal` | 116 399 104 | `3d3a2ddc8ff20423e58580e8ce77cbeafe497e5e09fc0991b1461befc67f151f` |

Sériový log a dôkazy prenosu sú v `build/pico-firmware-yocto-8fe2acda`
vrátane adresára `validation-minimal-peers-repeat`. Zatiaľ ide o skúšku
cez hub so sériovou konzolou a dočasným testovacím identifikátorom USB.
Fyzický priamy Windows USB test bol vykonaný aj skôr na vendor systéme.
Úplná kvalifikácia čistých hostiteľských systémov a trvalého eMMC
štartu zostáva otvorená.

Prvá fyzická deväťtestová sada dala štyri PASS, FAIL na čítaní stavu
pri verejnom bootstrape a štyri BLOCKED. Opakované čítanie zachováva
celkový limit aj autentifikáciu oboch Tor procesov. V opakovanej skúške
proces A dosiahol 100 %. Proces B ohlásil `ENOSPC` pri zápise konsenzu
do `/run`, kde bol rozbalený aj testovací Python. Ďalšie porovnanie
použije rovnakú samostatnú kapacitu pre testový stav mimo zväzku `/run`.
Logy oboch pokusov sú v `build/pico-firmware-yocto-8fe2acda`.

## Kandidáti bez WLAN

Výstup `build-pico-34eaa73c3c771e65879c` odstránil WLAN, ktorý
predtým zapínal bezdrôtovú vrstvu jadra. Oba WIC prešli kontrolou SPL,
konfigurácie bootu, SquashFS/XZ a oddielu `tor-state`. Výstupný lokálny
adresár `build/pico-firmware-yocto-34eaa73c` obsahuje manifesty, SBOM
a `SHA256SUMS`. Pri porovnávacích skúškach majú oba obrazy rovnaké
podmienky a samostatný dočasný `/tmp` stav. Produkčné eMMC zostáva
predmetom vlastnej akceptačnej skúšky.

| Obraz | WIC v bajtoch | SHA-256 WIC |
| --- | ---: | --- |
| `baseline` | 118 577 152 | `9e2e2c1f575eb780723da1bb690fe18efeeb601d54f9cfbb253dba07063207fa` |
| `minimal` | 115 738 624 | `b3adb15ce4eb033dd239a91ac1c06ab476980ac658e7d990f61fb0c7b3690c1d` |

## Fyzická skúška finálneho minimalu 27. novembra

Presné oddiely finálneho `minimal` obrazu opäť nabehli v RAM na
PICO‑IMX6UL. Obe strany prijali presný testovací text aj potvrdenie
doručenia medzi doskou a natívnym Windows Torom. Windows CLI pridalo
kontakt a prijalo potvrdenie ďalšej testovacej správy. Nový Tor Manager
v režime dosky zobrazil v tom istom spárovanom profile `Circuit ready`
a bootstrap `100%`. Prenosové logy sú v
`build/pico-firmware-yocto-34eaa73c/validation-minimal-peers-20261127-repeat`.

| Balík v `build/` | Overené súbory | SHA-256 archívu |
| --- | ---: | --- |
| `pico-release-win-x64-board-ready/TorManager-PICO-win-x64.zip` | 291 | `4c6c424b12c280b538e3738a2339bec134d169c7185422c5f8a4722f73736dbb` |
| `pico-release-linux-x64-board-ready/TorManager-PICO-linux-x64.tar.gz` | 289 | `208f54641d6c444e027d2a099839656b2772a96d9d79de1ac0ce521cfb451d01` |

Každý zabalený súbor prešiel kontrolou voči manifestu. Linuxové CLI
vypísalo pomoc a GUI zostalo spustené počas 13-sekundovej skúšky cez
Xvfb na Ubuntu 24.04.5 x64 vo WSL. Fyzické pripojenie k natívnemu Ubuntu
zostáva otvorené.

Na lokálnom USB kľúči je overená záloha v priečinku
`pico-emmc-backup-2026-11-27-verified`. SHA-256 sa zhoduje s eMMC pre
hlavnú oblasť s 3 825 205 248 bajtmi aj obe bootovacie oblasti, každú
s 2 097 152 bajtmi. Po overení sa kľúč odpojil v systéme dosky.
Log `original-emmc-backup-verified.log` je pri obrazoch. Samotná záloha
zostáva na kľúči pre obnovu.

Na fyzickom PICO prešiel `minimal` všetkými deviatimi povinnými skúškami.
Oba Tor procesy dosiahli verejný bootstrap 100 %. Prešli aj v3 onion,
integrita dát v oboch smeroch a opätovné pripojenie. Bootstrap trval
88,92 s, prvé onion spojenie 9,29 s a prenos 132 285 B/s. Priemerné
RSS Toru v pokoji bolo 45 883 685 B, maximum 50 298 880 B. Presné
výsledky sú v `online-minimal-result.json`. Pri príprave musel systemd
po vypršaní limitu ukončiť produkčný proces. Izolovaná skúška sa
spustila po overení, že žiadny proces Tor nezostal bežať.

Oba obrazy sú bez grafiky a WLAN. Baseline má 101 balíkov, minimal 93.
Rozdiel tvorí `ethtool`, šesť položiek `iputils` a `tor-pico-geoip`.
Kompresia SquashFS a menší inventár ušetrili 2 838 528 B.

Pôvodný U-Boot odmietol príkaz `bmode usb`. Sériový log zachytil návrat
do toho istého U-Boot promptu a UUU nezachytil nové USB ROM zariadenie.
Obnova štartom cez hardvérové nastavenie Serial Download ostáva na
overenie. [Príručka výrobcu, kapitola 4](https://www.mouser.com/datasheet/2/608/technexion_05242017_PICO-PI-IMX6UL-1214939.pdf)

## Rovnaká deväťtestová sada pre baseline a minimal

Oba obrazy dosiahli na tej istej fyzickej doske zhodne 9 z 9 PASS.
Porovnanie podľa nezmenených limitov projektu má výsledok `ACCEPTED`.
Nasledujúce hodnoty sú z jedného páru behov z RAM, s rovnakým jadrom,
Tor binárkou a verejnou sieťou. [Výsledky a kontrola limitov](physical-comparison.json)

| Metrika | Baseline | Minimal |
| --- | ---: | ---: |
| Veľkosť celého WIC | 118 577 152 B | 115 738 624 B |
| Veľkosť SquashFS | 25 755 648 B | 22 917 120 B |
| Priemerné RSS Toru v pokoji | 86,31 MiB | 43,76 MiB |
| Maximálne RSS Toru | 90,24 MiB | 47,97 MiB |
| Verejný bootstrap | 130,58 s | 88,92 s |
| Prvé onion spojenie | 14,07 s | 9,29 s |
| Priepustnosť | 123 697 B/s | 132 285 B/s |
| Priemerné CPU počas celého behu | 60,59 % | 86,06 % |

Priemer CPU vychádza z celej skúšky a baseline strávil dlhší čas pri
obnove onion spojenia. Logy behov, vrátane skorších pokusov, sú
v `build/pico-firmware-yocto-34eaa73c`.
