# CURRENT STATE

## Lokalna dopuna 30.12.2026. — TLS pri slanju računa na Linuxu

Na izolovanom Linuxu sa .NET 10 i probnim sertifikatom bez lokalnog izdavaoca prethodni klijent je poslije TCP povezivanja pokušao da preuzme izdavaoca preko AIA. Dok je taj zahtjev čekao, probni server je zatvorio vezu prije prve TLS poruke. Poslije oko 15 sekundi klijent je prijavio SecureConnectionError i EOF. Ovo je reprodukcija mogućeg uzroka. Za potvrdu na produkciji nedostaje direktan trag AIA zahtjeva.

Za RegisterInvoice na Linuxu klijent sada priprema svoj TLS lanac prije povezivanja, iz lokalno dostupnih sertifikata i PFX paketa, uz isključeno preuzimanje izdavalaca za taj lanac. Potpisni sertifikat ostaje isti. Provjera povjerenja i imena servera, zabrana preusmjeravanja i ručna potvrda ponavljanja ostaju na snazi. Nema automatskog ponavljanja, migracije ni izmjene mrežnih pravila.

Lokalno su provjereni TLS i mTLS preko loopback veze, nedostupan izdavalac, nepouzdan server, pogrešno ime servera, HTTP 307, potpis i XSD. PostgreSQL test pokriva dva uzastopna prekida, zastarjelu potvrdu i osam istovremenih potvrda sa jednim dodatnim slanjem istog računa. Gubitak odgovora na ponovljeno slanje blokira dalji pokušaj. Sačuvani uspješan odgovor se oporavlja bez slanja. Produkcija i stvarni računi nijesu mijenjani.

## Lokalna dopuna 30.12.2026. — potvrđeno ponavljanje nakon TLS prekida
Za običan bankovni račun sa dokazanim EOF prekidom tokom TLS povezivanja uvedena je posebna potvrda uz isti IKOF. Prije slanja provjeravaju se arhiva, cijeli sadržaj računa, profil i posljednja razmjena pod zaključavanjem. Kontrolisani test sa PostgreSQL bazom i simuliranim HTTPS odgovorom potvrdio je jedno ponovljeno slanje za osam konkurentnih zahtjeva. Neodređeni ishod ostaje blokiran. Bez migracije i produkcione objave.

## Lokalna dopuna — provjera dužine naziva stavke

Implementirana je zajednička Application provjera naziva stavke: obavezan naziv, najviše 50 UTF-16 kodnih jedinica, usklađeno sa lokalnim .NET validatorom zvaničnog PU `String50SType`. Predug naziv sada vraća HTTP 400 / `VALIDATION_ERROR`, sa detaljem `ITEM_NAME_TOO_LONG` i tačnim poljem `items[index].name`, umjesto dosadašnjeg pada kroz XSD i HTTP 500.

Provjera važi prije čuvanja/numeracije novog nacrta i prije sertifikata/slanja starijeg neposlatog ili neuspjelog računa. Nema automatskog skraćivanja niti promjene iznosa, negativnih korekcija ili postojeće normalizacije. Odbijanje starijeg računa ima audit sa correlation ID-jem. Oporavak iz već uspješnog PU odgovora i zaštita od nepoznatog/višestrukog ishoda ostaju prioritet, bez novog slanja.

Dodati su contract/XSD i API controller/middleware testovi (49/50/51/66 znakova, Unicode, tačno polje greške, bez rezervacije broja/čuvanja, stari nacrt, storno i oporavak). Detaljan ugovor i uputstvo za sajt su u [`PU_NAZIV_STAVKE_MAX_50_ZNAKOVA.md`](PU_NAZIV_STAVKE_MAX_50_ZNAKOVA.md). Nema migracije ni backfill-a; produkcija i `knjigovodstvoonline` nijesu mijenjani ovom dopunom. Deployment nije izvršen.

Lokalni build je prošao bez grešaka/upozorenja; contract i integracioni testovi su prošli, uključujući postojeće PostgreSQL regresije na privremenoj lokalnoj bazi koja je potom uklonjena. Opciona provjera sa razvojnim PFX-om je preskočena jer nije konfigurisan. Nije bilo slanja PU.

## Datum presjeka

18.11.2026. (lokalni razvoj); prethodni produkcioni presjek ostaje istorijski potvrđeno stanje.

## Lokalna dopuna — P1 administratorski pregledi

Dodati su pretraga i detalji računa, promet i PDV sa listom dokumenata koji ulaze u zbir, istorija pokušaja prema PU, operativni dnevnik API zahtjeva i precizniji audit filteri. Pregledi su izolovani po firmi i zaštićeni posebnim dozvolama. Odgovor PU i ishod lokalnog čuvanja prikazani su odvojeno; XML arhiva ostaje izvor dokaza.

Migracija i postupak provjere i popune istorije opisani su u [`ADMIN_PREGLEDI_LOKALNA_ISPORUKA.md`](ADMIN_PREGLEDI_LOKALNA_ISPORUKA.md), a ugovor za povezivanje sajta je u [`ADMIN_PREGLEDI_API_UGOVOR.md`](ADMIN_PREGLEDI_API_UGOVOR.md). P1 je postavljen na produkciju na commitu `eb23437`; 18.11.2026. primijenjena je popuna 16 istorijskih razmjena, pa je kontrolni prolaz vratio nula novih ili dopunjenih zapisa.

Odvojeni globalni pristup `platform:fiscal-read` i admin lista u `knjigovodstvoonline` su lokalna dopuna. Čitač ima samo dozvoljene GET rute i konkretne dozvole pregleda; stari ključ, konfiguracija firmi i fiskalni workflow nijesu izmijenjeni. P2 ostaje van ove dopune.

Lokalni build, provjere ugovora i integracioni testovi na privremenoj PostgreSQL bazi su prošli. EF model nema nepripremljenih promjena. Integracioni testovi uključuju izolaciju firmi, granice lokalnog perioda, zbir i izvore prometa, evidentiranje API grešaka te ponovljiv uvoz istorijskih dokaza. Opciona provjera sa razvojnim PFX-om nije izvršena jer nije konfigurisan.

## Lokalna dopuna — ORDER i sumarni računi

Implementirani su `Normal`/`Order`, priprema `Summary` isključivo iz fiskalizovanih ORDER izvora, serverski snapshoti referenci i iznosa, agregacija PDV-a po izvorima, mješovito stvarno plaćanje i informativna oznaka koja sprečava dvostruko evidentiranje prometa. Dodate su djelimične/potpune korekcije izvornih ORDER stavki, kontrola kumulativnih količina/PDV-a, korekcija već fiskalizovanog sumarnog prema novim uspješnim izvornim korekcijama, te informativno poništenje i ponovno zatvaranje sa ispravnim načinom plaćanja. Originalni ORDER ne mijenja fiskalni status pri zatvaranju; tek potpuna korekcija stvarnog prometa označava ga kao `StornoCreated`.

Nove rute, potvrde i granice podrške su u [`ORDER_SUMMARY_WORKFLOW.md`](ORDER_SUMMARY_WORKFLOW.md). Dodati su atomske ORDER veze, zaštita od dvostrukog zatvaranja, otkazivanje neposlatog sumarnog pri korekciji izvora, blokada nerazriješenog ishoda, audit, oporavak istog JIKR-a i praćenje nedovršenog usklađenja. Migracija `AddOrderSummaryWorkflow` nije primijenjena na postojeće baze. `BankOnly` zaštita trenutne produkcione firme nije promijenjena; ORDER kroz takav profil ostaje blokiran. Live PU prihvatanje novog toka nije provjeravano.

Završni solution build prolazi bez upozorenja/grešaka. Contract/XSD/potpis provjere i integracioni testovi su prošli, uključujući privremenu PostgreSQL bazu, dva konkurentna zatvaranja istog ORDER-a, idempotentni paralelni zahtjev, trku slanja/korekcije, rezervisane količine, rollback neuspješnog audita, poništenje/zamjenu i oporavak iz sačuvanog odgovora. EF model i migracija su usklađeni. Informativni dokumenti čuvaju poreze i sume u snapshotima referenci, bez novih artikala i ponovnog obračuna PDV-a.

## Lokalna dopuna — avansni workflow (detalji)

Implementirani su `Advance` sa bankovnom uplatom i identifikovanim kupcem, djelimično/potpuno korišćenje jednog avansa na konačnom računu, serverom određeni `AdvIIC`, zaštita firme/kupca/datuma/okruženja i atomske rezervacije iznosa. `advance-balance` razlikuje rezervisani, iskorišćeni i raspoloživi iznos te prikazuje još nefiskalizovana umanjenja. Neuspjelo slanje i lokalna greška poslije uspješnog PU odgovora ne oslobađaju rezervaciju.

Dodato je zasebno korektivno umanjenje avansa nakon konačnog računa, sa negativnim iznosima, izvornim poreskim stopama, `CorrectiveInv` referencom na avans i `IICRefs` referencom na konačni račun. Svako umanjenje zahtijeva pregled i zasebnu potvrdu fiskalizacije. Oporavak iz sačuvanog odgovora radi i za avansne konačne račune i za umanjenja, bez novog slanja PU. Umanjenje ne označava izvorni avans kao potpuno storniran.

Neiskorišćeni avans može se potpuno stornirati. Neposlati račun može se otkazati uz trajni audit i oslobađanje rezervacije; slanje otkazanog dokumenta blokirano je transakcionom provjerom stanja. Priprema storna i korišćenje avansa zaključavaju isti izvorni red baze.

Migracija `20261022164843_AddAdvanceInvoiceWorkflow` generisana je i provjerena na izolovanoj lokalnoj PostgreSQL bazi. Lokalni build, contract/XSD/potpis/recovery testovi i PostgreSQL integracione provjere prolaze. Postojeća razvojna i produkciona baza nijesu mijenjane, a ovaj korak nije poslao nijedan račun PU.

Storno konačnog računa plaćenog avansom je dopunjen (`ReturnToAdvance`). Neposlato umanjenje se atomarno otkazuje pri pripremi storna; prethodno nerazriješeno slanje blokira postupak do provjere/oporavka. Ako umanjenje nije fiskalizovano, uspješan storno vraća saldo. Ako umanjenje ima JIKR, poslije uspješnog storna priprema se i zasebno fiskalizuje pozitivno poništenje tog umanjenja, sa sopstvenim referencama, IKOF-om, JIKR-om, QR-om i auditom. Tek tada se u istoj transakciji oslobađa konkretna rezervacija; ostala korišćenja avansa ostaju netaknuta.

Nove rute su `GET /{finalId}/advance-storno` i `POST /{stornoId}/advance-restorations` ispod `/api/v1/fiscal/invoices`. Saldo prikazuje `pendingRestorationAmount`, a workflow prikazuje preostale dokumente/status. Oporavak storna i obnove iz sačuvanog odgovora ne šalje novi PU zahtjev i ne vraća saldo dvaput. Nepoznat transportni ishod ostaje `FiscalizationPending` do razrješenja. Ovo je vraćanje avansa na saldo, ne potvrda bankovnog povrata.

Dopunska migracija `20261022172636_AddAdvanceFinalStornoRestoration` i povezani contract/PostgreSQL testovi su dodati. Provjereni su pozitivni i negativni XML predznaci, više PDV stopa, idempotency, dozvole ruta, trka slanja umanjenja sa stornom, jedinstvena paralelna obnova i rollback lokalnog čuvanja poslije promjene salda. Live PU provjera nije izvršena i postojeće baze nijesu mijenjane.

Granice: jedan avans po konačnom računu zbog `UniquePayMethodType` u zvaničnom XSD-u; bankovni avansi za konkretne stavke/usluge; bez SVOUCHER-a i djelimičnog povrata ostatka. Opšte djelimične korekcije i `ERROR_CORRECTIVE` ostaju nezavršeni. Tačan API ugovor, obavezni tok protiv dvostrukog PDV-a i testne komande su u [`ADVANCE_INVOICES.md`](ADVANCE_INVOICES.md).

Zahtjev za više različitih avansa je provjeren, ali nije implementiran: tehnički v5 ugovor kombinuje jedinstven tip plaćanja i jedan obavezni `AdvIIC` za avans. Potrebno je zvanično pojašnjenje PU prije izmjene fiskalnog mapiranja. Dodati su testovi dva različita izvora bez promjene salda/čuvanja dokumenta i potpisanog XML-a koji pokazuje stvarno XSD odbijanje. Ovo nije tvrdnja da je poslovno zabranjeno koristiti više avansa, već da odgovarajuće fiskalno predstavljanje još nije potvrđeno.

## Sažetak

`Summa Fiscal API` ima funkcionalan fiskalni backend za Crnu Goru, provjeren prema zvaničnom EFI v5 XSD/WSDL ugovoru. Testno i produkciono okruženje su odvojeni, produkcioni profil firme je konfigurisan, fiskalni sertifikat je smješten u šifrovani vault, produkcioni ENU je registrovan kod Poreske uprave i kontrolisana produkciona aktivacija je završena.

Kontrolni bezgotovinski račun je uspješno fiskalizovan na testnom PU sistemu. Prvi stvarni bezgotovinski produkcioni račun od 121,00 EUR uspješno je fiskalizovan 02.08.2026. nakon pregleda nacrta i eksplicitne potvrde korisnika.

## Potvrđeni produkcioni kontekst

| Podatak | Vrijednost / status |
|---|---|
| Firma | SUMMA SUMMARUM D.O.O. |
| PIB | `02825767` |
| Proizvođač softvera | `gp177if699` |
| Softver | `Summa-fiscal-API` |
| Verzija | `1.0.1` |
| Kod sertifikovane verzije | `lq099vq111` |
| Održavalac | `qf401hk617` |
| Poslovna jedinica | `fx318ob312` |
| Operater | `zy624eg324` |
| Produkcioni ENU/TCR | `qb854nc171` |
| Interna oznaka ENU-a | `SUMMA-API-BANK-01` |
| Način plaćanja | samo `BankAccount` (`BankOnly`) |
| Produkcioni endpoint | `https://efi.tax.gov.me/fs-v1` |
| Aktivacioni status | `ProductionActive` |

Lični identifikacioni broj operatera, PFX sadržaj, privatni ključ i lozinka nijesu dio dokumentacije niti Git repozitorijuma.

## Završeno u Fiscal API-ju

### Fiskalni tok

- prijem, validacija i trajno čuvanje računa u PostgreSQL bazi;
- kupac kao nepromjenjivi snapshot na računu (PIB/ID, naziv, adresa, grad, država i TIC);
- period isporuke i rok plaćanja u domenu, bazi i EFI v5 XML-u;
- atomska numeracija po ENU uređaju i godini preko `invoice_sequences`;
- idempotency zaštita izolovana po firmi;
- IKOF/IIC generisanje;
- EFI v5 XML builder i validacija prema zvaničnom XSD-u;
- XML digitalni potpis;
- SOAP/mTLS komunikacija sa PU;
- parsiranje uspješnog odgovora i SOAP Fault-a;
- čuvanje JIKR-a i fiskalnog statusa;
- generisanje zvaničnog QR verifikacionog URL-a;
- trajno čuvanje request/response razmjene i metapodataka;
- audit kritičnih fiskalnih i administratorskih operacija.
- kontrolisani potpuni storno kao poseban negativni korektivni račun sa vezom ka originalnom IKOF-u;
- original dobija status `StornoCreated` tek kada korektivni račun dobije JIKR;

### Administracija i bezbjednost

- firme, poslovne jedinice, ENU uređaji i operateri;
- upload, inspekcija, aktivacija i istorija PFX/P12 sertifikata;
- AES-256-GCM šifrovani certificate vault;
- izbor sertifikata i fiskalnog profila prema firmi i okruženju;
- API klijenti sa hashovanim ključevima, granularnim dozvolama i tenant izolacijom;
- centralni klijent sa `platform:admin` pristupa svim sadašnjim i budućim firmama,
  ali za svaku fiskalnu operaciju i dalje mora imati njenu konkretnu dozvolu;
- administratorski audit sa correlation ID-em i identitetom aplikacije/korisnika;
- readiness provjera;
- trajna upozorenja o isteku sertifikata i background skeniranje;
- kontrolisana potvrda testa i produkciona aktivacija;
- zaključavanje fiskalne konfiguracije dok je produkcija aktivna.

### Produkcioni profil i ENU

- posebni Test i Production profili i pripadajući resursi;
- serverski zaključan produkcioni PU endpoint;
- `BankOnly` zaštita koja u produkciji odbija gotovinu, kartice, vaučere i druge načine plaćanja;
- potpisani i XSD-validirani `RegisterTCR` tok;
- produkcioni ENU uspješno registrovan i sačuvan sa PU TCR kodom;
- fiskalni sertifikat firme validiran prema PIB identifikatoru pravnog lica u Subject-u.
- PDV status izdavaoca mapira se iz auditovane konfiguracije firme, nije hardkodiran u XML-u;
- zvanični fiskalni broj trajno se čuva odvojeno od internog rednog broja i dostupan je sajtu kroz `GET` računa.

## Izvršene provjere

- kompletan solution build prolazi bez warninga i grešaka;
- contract provjere prolaze za IKOF, XML potpis, XSD, SOAP, QR, razmjenu, `RegisterTCR`, kupca i korektivni račun;
- potpuni storno sa negativnim stavkama i bankovnim povratom prolazi domensku validaciju i zvanični PU XSD;
- integracioni testovi prolaze za granularnu autorizaciju i tenant izolaciju;
- Entity Framework model i migracije su usklađeni;
- kontrolni račun od 1,21 EUR uspješno je fiskalizovan na testnom PU sistemu;
- testna potvrda je vezana za stvarni JIKR i aktivnu konfiguraciju;
- produkcioni ENU je stvarno registrovan na produkcionom PU sistemu;
- produkcioni režim je aktiviran tek nakon prolaska kontrolisanog workflow-a.
- prvi produkcioni račun dobio je IKOF `C99AF90FE4C1C9998020899DC1DBAD40` i JIKR `f46d961d-ba51-443c-8acf-ccf1f8bffda6`;
- potvrđeno je trajno čuvanje fiskalnog statusa i kompletne produkcione request/response razmjene.

## Važno ograničenje trenutnog stanja

`ProductionActive` znači da je fiskalni backend tehnički i konfiguraciono prebačen na produkcioni kontekst. To ne znači da je završen kompletan korisnički sajt niti da treba automatski poslati račun.

Još nijesu završeni:

- korisnički portal za unos i pregled računa;
- konačni PDF/štampa računa;
- e-mail isporuka računa;
- produkcijski secret manager i potvrđena off-site kopija vault ključa;
- automatizovani retry worker;
- potpuno usklađen offline/naknadni tok;
- opšte djelimične korekcije, `ERROR_CORRECTIVE` i preostali avansni scenariji navedeni u [`ADVANCE_INVOICES.md`](ADVANCE_INVOICES.md);
- monitoring i alert delivery kanal;

Produkcijski deployment je izvršen 02.08.2026. na Ubuntu 24.04 serveru: postojeći host PostgreSQL 16, Nginx/Certbot HTTPS na `fiscal.summasummarum.me`, te API, Worker i backup u Dockeru. API je zdrav, zaštićeni endpoint bez ključa vraća `401`, sva tri kontejnera koriste `restart: unless-stopped`, a dnevni PostgreSQL/vault/exchange backup je uspješno vraćen i provjeren u izolovanoj testnoj bazi. Nijedan račun nije poslat tokom deployment provjera.

Javna provjera `https://fiscal.summasummarum.me/health` vraća `Healthy`. Početna ruta `/` trenutno očekivano vraća `404` jer je na domenu objavljen backend API, a ne korisnički web interfejs. Domen se kasnije može koristiti i kao ulaz u klijentski softver, ali tek nakon implementacije prijave korisnika, tenant izolacije, prava pristupa, korisničkog portala i eksplicitne potvrde prije fiskalizacije. API ključ sistemske integracije nije zamjena za korisničku prijavu.

## Sljedeći korak

Za globalni fiskalni pregled: zasebno odobriti objavu dopune na API-ju i sajtu. Izdati poseban serverski ključ za čitanje i provjeriti pristup iz admin sesije. P1 popunu istorije nije potrebno ponoviti.

Za lokalnu dopunu od 22.10.2026: pregledati promjene i primijeniti avansnu migraciju uz kontrolisani deployment, zatim povezati korisničke ekrane sa ugovorom u `ADVANCE_INVOICES.md`. Live PU testovi i produkcioni računi nijesu izvršeni ovim korakom. Sljedeći pasus opisuje raniji plan sajta.

EF migracije za kupca, korektivni workflow i zvanični fiskalni broj primijenjene su na lokalnu razvojnu i produkcijsku bazu. Sljedeći korak je izrada korisničkog portala i serverske integracije u projektu `knjigovodstvoonline`; PDF/štampu pravi sajt prema [`WEBSITE_INVOICE_PDF_CONTRACT.md`](WEBSITE_INVOICE_PDF_CONTRACT.md). Svaki naredni produkcioni račun i dalje mora proći pregled nacrta i eksplicitnu potvrdu prije slanja.

Za detalje pogledati:

- [`PRODUCTION_PROFILE_AND_ENU.md`](PRODUCTION_PROFILE_AND_ENU.md)
- [`COMPANY_ONBOARDING_AND_CERTIFICATES.md`](COMPANY_ONBOARDING_AND_CERTIFICATES.md)
- [`WEBSITE_FISCAL_ADMINISTRATION_SPEC.md`](WEBSITE_FISCAL_ADMINISTRATION_SPEC.md)
- [`WEBSITE_FISCAL_API_INTEGRATION_GUIDE.md`](WEBSITE_FISCAL_API_INTEGRATION_GUIDE.md)
- [`MULTI_APP_TENANT_SECURITY.md`](MULTI_APP_TENANT_SECURITY.md)
