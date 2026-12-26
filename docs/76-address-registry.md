# Adresų rezervo registras · bandymų aplinka

2026-12-23 · Windows 0.4.45-dev · Android 0.3.54-dev

## Pasitikėjimo ribos

Registras skiria vieną anksčiau patikrintos partijos vietą konkrečiai užklausai. Jis nepasirašo mokėjimo. Darbinis profilis, archyvas ir klientas negali savarankiškai paskirti patvirtinimo raktų. Registrą administruoja atskira paskyra. Atkūrimą tikrina izoliuota programa. Tikrintojo ir telefono viešuosius raktus reikia sutikrinti nepriklausomai prieš diegiant politiką. Pirmas iš tinklo gautas raktas nepriimamas kaip patikimas.

| Sritis | Ką saugo | Kas gali keisti |
|---|---|---|
| PC | Stebėjimai, užšifruota kliento konfigūracija, patikrinti adresai | Naudotojo profilis. Jis neturi registro administratoriaus teisių |
| Registro katalogas | Politika, partijų sąrašai, šifruoti archyvai ir išdavimo knyga | Registro tarnyba ir operatorius |
| Atskira saugykla | Politikai ir knygai priskirtos kontrolinės sumos, panaudotos kartos, nuoseklus operacijų numeris ir rašytojo užraktas | Vienintelis registro rašytojas. Atkuriant registrą šios saugyklos negalima atsukti |
| Izoliuotas tikrintojas | Nepriklausomai gauta partijos tapatybė, patikrintas archyvas, atskiras patvirtinimo raktas | Operatorius. Registrui perduodamas tik rezultatas |
| Telefonas | Vietinis patvirtinimo veiksnys ir patvirtintų partijų tapatybės | Susietas telefonas po PIN ir sistemos patikros |

Trečiame tome saugoma nuosekli kontrolinių įrašų seka. Ji susieja politiką, išdavimo knygos numerį, turinį ir patvirtinimo raktus. Grąžinus pirmus du katalogus į ankstesnę būseną, registras sustabdo išdavimą. Bandymuose naudojama laikina kita failų sistema. Ji neišlieka po perkrovimo ir netinka tikram registrui. Eksploatuojant būtina užtikrinti, kad rašytojas negalėtų trinti ar perrašyti ankstesnių kontrolinių įrašų. Atsukus visus tris katalogus kartu apsauga nebegalioja. Eksploatacijai reikalingi atskiri atkūrimo domenai, patikimas laikas ir nepriklausomas administravimas. Įrašų negalima trinti siekiant pašalinti neatitiktį. Po sutrikimo pirmiausia sustabdyti išdavimą, sutikrinti operacijos numerį ir visų trijų saugyklų būsenas. Jei jų sutikrinti nepavyksta, senų adresų iš naujo neskirti.

## Izoliuotas bandymas

Linux aplinkoje reikia Rust, OpenSSH, Python su cryptography ir .NET 10. Scenarijus naudoja laikiną katalogą, laikinus SSH raktus, tik vietinę jungtį ir sintetinius duomenis. Pasirinkta paskyra turi būti paprastas naudotojas. Atskiros Windows diegimo teisės nereikalingos.

```sh
cargo build --locked -p wv-core --features tpm-short --bins
cargo test --locked -p wv-core --features tpm-short --lib -- address_protection reserve_audit_ bitcoin_transfer::protected
cargo test --locked -p wv-core --features tpm-short --test address_protection_issuance
dotnet build tests/SftpProfile.Integration
python3 scripts/qa/test-address-registry.py target/debug/walletvault-registry --desktop
dotnet run --project tests/AddressProtection.Integration
```

## Darbo eiga

1. Sukurti tris tuščius privačius katalogus, kurių teisės 0700. Katalogai turi būti pasiekiami skirtingais absoliučiais keliais, vienas negali būti kito viduje. Kontroliniams įrašams privaloma kita failų sistema nei pirmiems dviem. Pirmame kataloge naudoti partijos bylos pavadinimą `<UUID>.json` ir nepriklausomai nuskaitytą šifruotą archyvą `<SHA-256>.wvbackup`. Archyvas ir partija turi atitikti tą pačią profilio kartą. Registre laikyti tik šifruotą kopiją.
2. Tik administravimo aplinkoje paleisti `walletvault-registry init <registro-katalogas> <atskira-saugykla> <kontroliniai-įrašai>`. Per standartinę įvestį pateikti griežtai tipizuotą `Policy` iš `address_protection/registry.rs`. `version` yra 2. `profile`, `generation`, `revision`, `mode`, `phone`, `phone_key`, `recovery_key`, `expires`, `enabled` ir `batches` nusako administratoriaus patvirtintą būseną. Laikas nurodomas sekundėmis nuo Unix epochos. Abiejų režimų išsamūs sintetiniai pavyzdžiai yra bandymų scenarijuje.
3. Išoriniam klientui leisti tik fiksuotą SSH komandą `walletvault-registry serve <registro-katalogas> <atskira-saugykla> <kontroliniai-įrašai>`. Komandos argumentų iš kliento nepriimti. Uždrausti terminalą, agento perdavimą, jungčių nukreipimą ir prisijungimą slaptažodžiu. Atskiros administravimo komandos per šią jungtį nepasiekiamos. Susiejimo duomenis laikyti už profilio ir kopijų ribų.
4. Siųsti vieną 2 versijos JSON užklausą, po jos užbaigti įvestį. `Request` apima versiją, profilį, kartą, reviziją, partijos UUID ir `action`. `stage` susieja vienkartinę užklausą su visa partija ir archyvu. Po 600 sekundžių reikalinga nauja patikra.
5. Atskiroje aplinkoje `walletvault-verify-reserve` priima privatų kanalą. Pirmoji eilutė yra vietoje paruoštas `Job` su `file`, `batch`, `challenge`, `expected_commitment`, `recovery_key` ir `phone_key`. Failo kelias, patvirtinta partija ir raktai turi ateiti iš operatoriaus saugyklos. Tolesnes eilutes sudaro vien tik iš saugyklos gauti tikrintojo duomenys, archyvo slaptažodis bei atitinkamo režimo atkūrimo kodas arba poros kanalo duomenys. Nesaugoti jų komandų istorijoje, žurnaluose ar failuose. „Maximum“ išveda vieną autentifikuotą užklausą telefonui ir priima atitinkamą užšifruotą atsakymą. Protokolo pavyzdžiai yra `verifier::exchange` ir abiejų režimų `reserve_audit_` bandymuose. Tai programinė sąsaja. Produkcinio paslapčių perdavimo mechanizmo čia nėra.
6. Tik gavus teigiamą rezultatą perduoti `certify`. „Maximum“ būtinas atskiro telefono parašas. Telefonas sutikrina susiejimą, partijos paskirtį, visus adresus ir susiejimo tapatybę. Negalima vieno įrašo atkūrimo patikros laikyti visos partijos patvirtinimu.
7. `inventory` skelbia likusias vietas ir jau išduotų užklausų identifikatorius. `issue` įrašo paskyrimą prieš atiduodama adresą. Nutrūkus ryšiui atverti tą patį UUID su ta pačia plano tapatybe. Saugykloje įrašytas numeris ir istorija tikrinami ir kartojant skaitymą. `record` bei `status` susieja operacijos identifikatorių su konkrečiu paskyrimu. Nežinomos baigties atveju pakartotinai nesiųsti.
8. Keičiant tapatybę naudoti `update` su didesne revizija, nauja karta, išjungtu išdavimu ir tuščiu partijų sąrašu. Tik po naujos patikros atskirai pridėti naujas partijas. Senos kartos, jau skirtos vietos ir pakartotinis to paties adreso įtraukimas atmetami. Kopijos pakeitimui reikalinga nauja partija.

## Bandomosios Windows darbo vietos registravimas

Registravimo priemonė yra atskira nuo WPF. Naudoti tik izoliuotame bandymų profilyje. Viešą konfigūraciją parengia operatorius pagal patikrintą profilį ir registro politiką. Reikia tiksliai šių JSON laukų, jų pavadinimai skiria raidžių dydį.

| Laukai | Reikšmė |
|---|---|
| `Host`, `Port`, `User`, `Fingerprint` | Registro SSH serveris, prievado numeris, ribota paskyra ir iš anksto sutikrintas OpenSSH `SHA256` atspaudas be lygybės ženklo |
| `Profile`, `Wallet`, `Generation`, `Batch` | Keturi UUID iš patikrintos profilio ir partijos tapatybės. `Profile` yra bendro kredencialo ID |
| `Revision`, `Commitment` | Teigiamas registro revizijos numeris ir 64 mažųjų šešioliktainių simbolių partijos kontrolinė suma |
| `Mode`, `Remote` | „Standard“ arba „Maximum“, loginis požymis, ar profilis yra SFTP serveryje |

1. Atskiru patikimu kanalu gauti tikslių JSON failo baitų SHA-256 iš administratoriaus. Sutikrinti profilį, piniginę, serverį ir partiją. Iš tos pačios bylos savarankiškai apskaičiuota suma neįrodo kilmės.
2. Uždaryti programą. Įprasto „Windows“ naudotojo vardu vykdyti žemiau pateiktas komandas. `$PatvirtintaSuma` yra nepriklausomai gauta kontrolinė suma. Failo turinyje negali būti slaptažodžių, privačių raktų ar susiejimo paslapčių.

```powershell
dotnet restore apps/registry-setup --locked-mode
dotnet run --project apps/registry-setup --no-restore -- enroll .\public-config.json $PatvirtintaSuma
dotnet run --project apps/registry-setup --no-restore -- check .\public-config.json $PatvirtintaSuma
```

3. Išvestyje patikrinti, kad abiejų komandų viešasis SSH raktas sutampa. Perduoti administratoriui tik šį viešąjį raktą. Leisti tik fiksuotą registro komandą kaip nurodyta darbo eigoje. Darbo vieta sugeneruoja atskirą SSH tapatybę, vietinėje byloje ją saugo tik po DPAPI apsaugos. Komanda į tinklą nesijungia.
4. `update` priima tik didesnę reviziją su tuo pačiu serveriu, paskyra, režimu, profiliu, karta ir pinigine. Keičiant partiją kartu būtina keisti jos kontrolinę sumą. Kiekvienai naujai konfigūracijai gauti naują patvirtintą SHA-256.
5. Atšaukiant registraciją pirmiausia panaikinti viešojo rakto leidimą serveryje. Su dabartiniu failu ir jo suma paleisti `withdraw`. Vietinė apsaugota byla pervadinama, išlieka šiame kompiuteryje ir WPF jos nebenaudoja. Vien pervadinimas neatšaukia prieigos serveryje. Serverio, kartos arba režimo keitimas reikalauja naujos registracijos.

Patikra atliekama su `dotnet run --project tests/SftpProfile.Integration -- --registry-enrollment`. „Windows“ VPS išbandyta registracija, tapatybės sutapimas su tikru WPF skaitytuvu, netinkami parametrai, sugadintas DPAPI įrašas, atnaujinimas ir išjungimas. „Linux“ tikrinamas tik viešos konfigūracijos nuskaitymas. Ši priemonė neregistruoja telefono ar atkūrimo tikrintojo ir nepatvirtina archyvo.

## Windows ir išleidimo ribos

„Address visibility → Address reserve“ BTC langas priima tik iš anksto parengtą Windows naudotojo DPAPI konfigūraciją, saugomą `%LocalAppData%\WalletVaultRegistry\<profile>\<wallet>.dpapi`. Jos schema aprašyta `AddressRegistryClient.cs`. Neimportuoti konfigūracijos iš piniginės atsarginės kopijos. Klientas tikrina SSH serverio tapatybę, hibridinį raktų apsikeitimą, profilį, reviziją, paskirtį, adresą, įrašo tapatybę ir šios sesijos patikrą. SFTP sesija laiko vietinius profilio ir rašymo užraktus per visą užklausą, tikrina „session.lock“ ir nuskaityto „current.wvs“ kontrolinę sumą tiek prieš registro užklausą, tiek gavus atsakymą. Klaidos atveju QR nerodomas. Pametus atsakymą skyrimas gali būti išlikęs. Jį reikia atverti su tuo pačiu identifikatoriumi.

## Antros versijos diegimas

Naudojant SFTP, politikos `sftp.directory` yra kanoninis profilio katalogas serverio pusėje, `sftp.hash` yra administratoriaus patikrinta `current.wvs` SHA-256 suma. Klientas pateikia `lease.head` ir `lease.owner` su profilio ir sesijos sumomis. Registro procesas ir atnaujintas klientas naudoja bendrą išskirtinį katalogą `.walletvault-head.lock`. Būsena tikrinama prieš skyrimą ir po jo. Pakeitus darbinį profilį reikia patvirtinti naują sumą ir padidinti politikos reviziją. Užrakto negalima šalinti, kol veikia bent vienas rašytojas. Sutrikus ryšiui tikrinti tą patį užklausos UUID. Vietinio profilio politikai ir užklausai šie laukai nepateikiami.

Skirtingo įrenginio numerio patikra neįrodo administravimo nepriklausomumo. Turi būti ribojamas tiesioginis SFTP rašymas, visi rašytojai turi naudoti tą patį užraktą. Su 1 versijos taisyklėmis 2 versija neveikia. Nenaudoti `init` senai istorijai pakeisti. Išdavimą palikti sustabdytą, kol istorija ir visi anksčiau skirti adresai bus nepriklausomai sutikrinti. Atšauktų patvirtinimo raktų arba ankstesnės kartos negalima įregistruoti pakartotinai.

Prieš darbą su lėšomis dar reikalinga nepriklausoma nuolatinė kontrolinių įrašų saugykla, patikrintas administratorių ir tapatybių registravimas bei fizinių įrenginių patikra. Įprastas pasirašymas naujos grąžos ar perkėlimo plano nepriima. P3 bandymai nevykdo transliacijos į tinklą.

## P2.7 ir P3.1–P3.4 · bandymo įrašymas

Užklausos versija 2. Operacija `claim` tiksliai susieja paskyrimą, operacijos identifikatorių ir atsakymo vienkartinį numerį. BTC atveju sekos nėra ir ankstesnių operacijų sąrašas tuščias. „Ethereum“, „Base“, „Arbitrum“ bei TRON atveju kiekvieną kartą perduodamas tas pats sekos identifikatorius ir visi anksčiau patvirtinti operacijų identifikatoriai teisinga tvarka. `record` negali pradėti bandymo. Ji leidžia įrašyti konkrečios operacijos rezultatą arba panaikinti ankstesnį patvirtinimą. `status` grąžina ir ankstesnes bei ginčijamas operacijas. Tolesnė `resume_move` užklausa atkuria tą patį paskyrimą tik patvirtintai istorijai. Ji neįgalioja siųsti.

`RemoteAttempts` perduoda užklausą per kliento pateikiamą autentifikuotą kanalą. Tikrinamas visas kanoninis registro atsakymas. Praradus atsakymą, gavus ankstesnės užklausos atsakymą ar nepatvirtinus įrašo, siuntimo funkcija nekviečiama. Patikimas kliento ryšys, patvirtinimo šaltinis ir galutinis tinklo rezultatas yra atskiros sąlygos. Registro kvitas savaime neįrodo pasirašymo ar įtraukimo į bloką. Įprasto profilio mokėjimai šio bandymų kelio dar nenaudoja.

Kiekvienas naujo kliento kreipimasis į registrą turi vienkartinį atsakymo numerį. Nuolatinis gavimo užklausos ID lieka toks pat ir po ryšio sutrikimo. „Windows“ tikrina numerį ir skiriant adresą, ir skaitant sąrašą. Senas serveris, kuris negrąžina numerio, šiam klientui netinka. Pirmiausia reikia atnaujinti tarnybą, išlaikant visus tos pačios v2 instaliacijos duomenis.

Pervedimams skirtas branduolio klientas sutikrina išduotą įrašą su iš anksto patikrinta partija. Šifruotame veiksmų žurnale saugomas ir pirminės užklausos ID. Atkūrus programą `resume_destination` sutikrina ankstesnes operacijas, pirmo plano santrauką, paskirtį ir adreso priskyrimą. Nepateikus ID arba nesutapus bent vienam įrašui, naujas adresas automatiškai neskiriamas. Kiekvienam tolesniam žingsniui reikia atskiro patvirtinimo. „Unix“ bandymuose pasirašytų mokėjimų seka vykdoma per `registry::serve` su laikinais tomais. SSH ryšys su atskiru procesu tikrinamas papildomai.

## Rezervo partijos patikra prieš išdavimą

1. Bandomajame profilyje pasirinkite tinklą ir paskirtį. Vedlys kuria nuo vieno iki dešimties įrašų. Prieš kiekvieną kūrimą branduolys tikrina seką, likusias vietas ir preliminarų profilio bei archyvo dydį. Dydžio įvertis negarantuoja, kad diske užteks laisvos vietos. Kiekvienas įrašas turi tą patį partijos identifikatorių ir savo eilės numerį su bendru kiekiu.
2. Išsaugokite naują pilną archyvą. Atverkite „Test reserve recovery“ ir įrašykite nepriklausomai patikrintą esamos registro kartos identifikatorių. Patikrinkite visus narius ta pačia eilės tvarka. Neužbaigta partija lieka užblokuota. Senesni įrašai be bendro kiekio netampa rezervu po paprasto pervadinimo.
3. Pasirinkite archyvą ir atlikite atkūrimo patikrą. „Standard“ reikalauja originalaus atkūrimo kodo, „Maximum“ naudoja telefono patvirtinimą per USB. Rezultato lange patikrinkite archyvo ir partijos santraukas. Eksportuojamame JSON yra vieši adresai ir profilio identifikatoriai. Sąrašas susieja adresus tarpusavyje, todėl perduokite jį tik numatytam tikrintojui.
4. Izoliuotoje aplinkoje tikrintojas savarankiškai atkuria visus narius iš to paties archyvo. Sutikrinkite abi santraukas su nepriklausomai gautais duomenimis. Vien Windows ataskaita negali įtraukti partijos į politiką, pasirašyti už tikrintoją ar suteikti leidimo naudoti adresą.
