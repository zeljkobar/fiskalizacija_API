# Naziv stavke za fiskalizaciju: najviše 50 znakova

Namjena: uputstvo za aplikaciju koja koristi Summa Fiscal API. API provjera naziva je implementirana lokalno, bez deploymenta na produkciju. Puni opis i poseban kraći naziv u klijentskoj aplikaciji ostaju prijedlog; nova polja nijesu dodata u Fiscal API.

## 1. Potvrđeno pravilo Poreske uprave

Zvanična EFI v5 XML šema propisuje da naziv stavke, atribut `N`, koristi tip `String50SType`:

```xml
<attribute name="N" type="me:String50SType" use="required" />

<simpleType name="String50SType">
  <restriction base="string">
    <minLength value="1" />
    <maxLength value="50" />
  </restriction>
</simpleType>
```

Izvor u Fiscal API projektu: `docs/official_pu_v5/FiscalService_v5_official.xsd`, definicija naziva stavke i tipa `String50SType`.

Dozvoljeno je **od 1 do 50 znakova, uključujući razmake**. Tačno 50 je dozvoljeno. Ograničenje je iz šeme PU, a ne proizvoljno ograničenje naše aplikacije. XML `N` nije broj dokumenta, nego naziv pojedinačne stavke.

Primjer koji je zaustavljen lokalnom XSD provjerom:

```text
AUTOCAD lisp routine for automatic creation of TROP table contours
```

Ovaj naziv ima 66 znakova. Mogući kraći naziv, koji korisnik treba da potvrdi:

```text
AUTOCAD LISP routine - TROP table contours
```

## 2. Obavezna provjera u aplikaciji

- Provjeravati svaku stavku prije slanja nacrta u Fiscal API, na backendu i u formi. Obuhvatiti fakture, POS, avanse, korekcije i uvoz koji kreira fiskalne stavke, gdje su ti tokovi podržani.
- Provjeravati stvarnu vrijednost koja će se poslati kao `items[index].name`, a ne samo naziv u šifarniku ili naziv vidljiv na PDF-u.
- Ne prihvatati prazan naziv ili naziv sastavljen samo od razmaka.
- Za duži naziv zaustaviti slanje i označiti konkretnu stavku. Prikazati poruku: „Naziv stavke za fiskalizaciju može imati najviše 50 znakova, uključujući razmake.“
- Prikazati brojač znakova. Ne koristiti samo HTML `maxlength`: uvoz i direktni API pozivi moraju imati istu serversku provjeru.
- Ako se uklanjaju početni/završni razmaci ili uvodi Unicode normalizacija, usaglasiti obradu na oba kraja. Provjeravati i prikazati istu konačnu vrijednost koja se čuva i šalje. Ne prepravljati unutrašnje razmake ili sadržaj bez potvrđenog pravila.
- API koristi C# `value.Length`, odnosno UTF-16 kodne jedinice, usklađeno sa stvarnim ponašanjem .NET XSD validatora u ovom projektu. Klijentski JavaScript treba koristiti `value.length` nad istom konačnom vrijednošću, ne UTF-8 bajtove, `[...value].length` ili dužinu XML-a poslije escape-ovanja. Slova č/ć/š/đ/ž zauzimaju po jednu jedinicu; emoji izvan osnovne ravni dvije; kombinovani akcenat se broji zasebno. Test sa zvaničnim XSD-om potvrđuje da 25 emoji prolazi, a 26 ne prolazi. XML nedozvoljeni znakovi ostaju zasebna validacija. Nije uvedena nova Unicode normalizacija.

## 3. Puni opis i kraći fiskalni naziv

Preporučeno rješenje za aplikaciju koja mora čuvati duge nazive:

1. Sačuvati puni naziv/opis stavke u aplikaciji.
2. Omogućiti poseban „Naziv za fiskalizaciju“ sa najviše 50 znakova.
3. Ako puni naziv zadovoljava ograničenje, može se koristiti bez dodatnog unosa. Ako ne zadovoljava, tražiti kraći naziv i potvrdu korisnika.
4. U postojeće API polje `items[index].name` slati odobreni kraći naziv. On se u Fiscal API-ju čuva kao naziv fiskalne stavke i prenosi u XML atribut `N`.
5. Na računu/PDF-u prikazati fiskalni naziv, a puni opis može ostati dodatna opisna informacija u aplikaciji i štampi. Ne tvrditi da je dodatni opis poslat ili potvrđen kod PU.
6. Čuvati snapshot oba podatka uz lokalni dokument. Naknadna izmjena šifarnika ne smije promijeniti istorijski račun ili njegovu ponovnu štampu.

„Puni opis“ i „Naziv za fiskalizaciju“ su prijedlog lokalnih polja aplikacije. Ne dodavati izmišljeno XML polje niti očekivati da postojeći Fiscal API prihvata novo polje opisa bez zasebnog ugovora.

**Ne skraćivati automatski na prvih 50 znakova.** To može promijeniti značenje ili učiniti različite usluge nerazlučivim. Dozvoljen je prijedlog kraćeg naziva koji korisnik pregleda i potvrđuje.

## 4. Implementirana zaštita u Fiscal API-ju (lokalno)

Zajedničko Application pravilo `FiscalItemNameRules` provjerava naziv prije prihvatanja novog nacrta (prije rezervacije broja i čuvanja) i prije slanja starijih računa u statusu `ReadyForFiscalization` ili `FiscalizationFailed`. Provjera u submission toku prethodi učitavanju sertifikata, generisanju/potpisivanju XML-a i PU transportu. Postojeći `Trim()` naziva ostaje nepromijenjen; API ne skraćuje sadržaj automatski.

Oba endpointa (`POST /api/v1/fiscal/invoices` i `POST /api/v1/fiscal/invoices/{id}/fiscalize`) koriste postojeći HTTP 400 odgovor sa `VALIDATION_ERROR` i detaljem `ITEM_NAME_TOO_LONG`, vezanim za `items[index].name` (indeks od nule). Primjer:

```json
{
  "success": false,
  "data": null,
  "error": {
    "code": "VALIDATION_ERROR",
    "message": "Podaci fiskalnog računa nijesu ispravni.",
    "details": [
      {
        "code": "ITEM_NAME_TOO_LONG",
        "field": "items[0].name",
        "message": "Naziv stavke za fiskalizaciju može imati najviše 50 znakova, uključujući razmake."
      }
    ]
  },
  "correlationId": "..."
}
```

Prazan naziv i naziv samo od razmaka i dalje daju `ITEM_NAME_REQUIRED`. Klijent treba mapirati `error.details[].code` i `field`, ne samo glavni `error.code`. Correlation ID ostaje u odgovoru. Odbijanje starijeg računa se evidentira kao `FISCAL_INVOICE_VALIDATION_FAILED`, bez sirovog naziva, XML-a ili tajni u auditu. Postojeći operativni API dnevnik obrađuje `VALIDATION_ERROR` bez promjene.

Validacija ne čuva nevažeći novi nacrt i ne rezerviše broj; kod starijeg nacrta ne mijenja status, naziv, IKOF, cijene ili iznose. Ne kreira novu fiskalnu razmjenu. Oporavak postojećeg uspješnog PU odgovora ima prednost nad novom provjerom naziva; nepoznat ishod i više uspješnih odgovora ostaju blokirani postojećim pravilima. Nova provjera ne prepravlja retroaktivno već prihvaćen račun.

XSD validacija prije transporta ostaje obavezna. Poznata greška korisničkog podatka ne treba da se prikazuje kao generički HTTP 500. Ne mijenjati zvanični XSD da bi duži naziv prošao.

U istoj šemi kod stavke (`C`, kada je prisutan) i jedinica mjere (`U`) takođe koriste `String50SType`. Ova dopuna je ograničena na naziv `N`; ne uvodi nove strukturisane provjere koda i jedinice mjere. Završna XSD provjera ostaje za ostala XML ograničenja.

## 5. Postojeći račun i bezbjedno ponavljanje

Kod dijagnostikovanog pokušaja greška je nastala prije PU transporta. To ne znači da svaki HTTP 500 dokazuje da račun nije poslat.

Prije ispravke postojećeg dokumenta provjeriti sve ranije pokušaje, IKOF, JIKR i sačuvane odgovore. Ne mijenjati fiskalizovan ili nerazriješen dokument i ne kreirati novi pokušaj ako postoji uspješan odgovor koji treba oporaviti.

Za dokument za koji je potvrđeno da nije poslat koristiti podržani tok izmjene nacrta ili otkazivanja neposlatog dokumenta i pripreme zamjene. Ne mijenjati bazu ručno, ne brisati fiskalne dokumente i ne zaobilaziti postojeća pravila idempotency ključa. Sama izmjena šifarnika možda ne mijenja već sačuvani snapshot fiskalnog nacrta.

Ova ispravka naziva ne smije promijeniti količine, cijene, poreze, plaćanja ili predznake storna. Ne slati produkcioni račun bez pregleda i eksplicitne potvrde korisnika.

## 6. Testovi prihvatanja

- Prazan naziv i naziv samo od razmaka: blokirano, uz jasno označenu stavku.
- Naziv od 49 i 50 znakova: prolazi provjeru dužine i zvaničnu XSD provjeru naziva.
- Naziv od 51 i 66 znakova: strukturisana validaciona greška prije transporta, bez poziva PU.
- Više stavki: greška tačno označava predugačak naziv, ostale stavke nijesu prepravljene.
- Provjeriti slova č/ć/š/đ/ž, znak `&`, Unicode znak izvan osnovne ravni i kombinovani akcenat. Brojanje i XML escape-ovanje ne smiju tiho promijeniti naziv.
- Uvoz i direktni API poziv ne mogu zaobići provjeru forme.
- Sačuvani stariji nacrt sa predugim nazivom takođe se zaustavlja prije transporta.
- Za klijentsku aplikaciju, kada uvede odvojena lokalna polja: puni opis ostaje sačuvan, korisnik potvrđuje kratki naziv, a snapshot i štampa koriste odgovarajuće podatke. Ovo nije implementacija UI-a u Fiscal API-ju.
- Postojeći fiskalizovani računi, iznosi i negativne korekcije ostaju nepromijenjeni.
- Testovi koriste simulirani PU transport i zvanični lokalni XSD. Nijesu odobrenje za stvarno slanje.

Automatizovane provjere: `ItemNameChecks` u `Summa.Fiscal.ContractChecks` i `ItemNameApiChecks` u `Summa.Fiscal.IntegrationTests`, uz postojeće regresione testove avansa, storna, ORDER/sumarnih računa i oporavka. Razvojni PFX test je opcion i preskače se ako PFX nije konfigurisan.

Za ovu API dopunu nije potrebna migracija baze ni backfill. Postojeći dokumenti se ne prepravljaju. Produkcioni deployment i dorada klijentskog sajta su zasebni koraci i nijesu izvršeni.

## 7. Rezultat lokalne provjere

- `dotnet build Summa.Fiscal.sln --no-restore` — prošao, bez grešaka i upozorenja.
- `dotnet run --no-build --project tests/Summa.Fiscal.ContractChecks` — prošao; opciona provjera sa razvojnim PFX-om preskočena jer PFX nije konfigurisan.
- `dotnet run --no-build --project tests/Summa.Fiscal.IntegrationTests` — prošao, uključujući nove controller/middleware provjere i postojeće PostgreSQL regresione testove. `SUMMA_FISCAL_TEST_ADMIN_CONNECTION` je postavljen samo za proces testa na lokalni server; test je napravio i uklonio zasebnu privremenu bazu.

Ova dopuna ne uključuje izmjenu produkcione baze, slanje računa PU niti deployment. Commit/push koda i dokumentacije su odvojeni od produkcionog deploymenta.
