# Kansas Weed ID

Photograph a plant, find out whether it is a regulated weed in Kansas, and see how to control it legally.

The app runs on Android and Windows. Everything except photo identification works with no signal. Version 1 is for one user on one device: there are no accounts, and nothing is sent anywhere except the photos you choose to identify.

All regulatory text in the app is copied from the documents in `source-docs/`. It is never paraphrased, and no herbicide, rate, agent or method is added from anywhere else. Where a document does not say something, the app leaves it empty and says so.

## What is in the repository

| Path | What it is |
|---|---|
| `source-docs/` | The source documents: the KDA control-method PDFs, the federal quarantine order, the K-State guide, and a few small configuration files for the importer |
| `data/weeds.json` | Everything the importer read from the documents. The app loads this file. |
| `data/weeds-summary.txt` | A one-page summary of `weeds.json`, with the importer's warnings and source notes, for checking an import by eye |
| `src/WeedData.Importer/` | Console program that reads `source-docs/` and writes `data/weeds.json` |
| `src/KansasWeedId.Core/` | Data model, storage, matching, rotation, reminders and sightings logic. No user interface. |
| `src/KansasWeedId.App/` | The .NET MAUI app (Android and Windows) |
| `tests/` | Tests for the importer and for Core |

## Setup

You need:

- The .NET 11 SDK (`global.json` pins 11.0.100 or a later 11.0 feature band)
- The MAUI workload: `dotnet workload install maui`
- For Android: an Android SDK and a JDK, plus a phone with USB debugging or an emulator. The MAUI workload does not install these. They come with Visual Studio's .NET MAUI workload or with Android Studio, or from the command line:
  `dotnet build src/KansasWeedId.App -f net11.0-android -t:InstallAndroidDependencies -p:AcceptAndroidSdkLicenses=True`
- For Windows: Windows 10 version 1809 or later

Build and test:

```
dotnet test KansasWeedId.slnx
dotnet build src/KansasWeedId.App -f net11.0-windows10.0.19041.0
dotnet build src/KansasWeedId.App -f net11.0-android
```

`dotnet test KansasWeedId.slnx` also builds the app, so it needs the Android SDK too. To run the tests without it, test the two test projects under `tests/` one at a time.

Run on Windows:

```
dotnet run --project src/KansasWeedId.App -f net11.0-windows10.0.19041.0
```

Run on a connected Android phone or a running emulator:

```
dotnet build src/KansasWeedId.App -f net11.0-android -t:Run
```

iOS is not built. It needs a Mac, which was not available.

### Building installable packages

Android `.apk` (signed with the SDK's debug key, which is enough to install it on your own phone):

```
dotnet publish src/KansasWeedId.App -f net11.0-android -c Release -p:AndroidPackageFormat=apk
```

The file is `src/KansasWeedId.App/bin/Release/net11.0-android/publish/com.kansasweedid.app-Signed.apk`. Copy it to the phone and open it; Android asks you to allow installing from that source.

Windows `.msix` (needs a signing certificate whose subject is `CN=Kansas Weed ID`, in your personal certificate store; pass its thumbprint):

```
dotnet publish src/KansasWeedId.App -f net11.0-windows10.0.19041.0 -c Release -p:WindowsPackageType=MSIX -p:RuntimeIdentifierOverride=win-x64 -p:GenerateAppxPackageOnBuild=true -p:AppxPackageSigningEnabled=true -p:PackageCertificateThumbprint=<thumbprint> -p:AppxBundle=Never -p:UapAppxPackageBuildMode=SideloadOnly
```

The package is written under `src/KansasWeedId.App/AppPackages/`, with the Windows App Runtime it depends on in `Dependencies/x64/`. To install it on a PC: trust the certificate once (open the `.cer`, Install Certificate, Local Machine, "Trusted People"; this needs administrator rights), install `Microsoft.WindowsAppRuntime` from `Dependencies/x64/` if the PC does not have it, then open the `.msix`.

A package built on a machine that has `BuildSecrets.Local.cs` carries that Pl@ntNet key. `.gitignore` excludes `dist/`, `*.apk` and `*.msix`. Do not pass such a package to other people.

## Where to put the PDFs

| Document | Where it goes |
|---|---|
| A KDA "Official Control Methods" PDF for a state or county-option weed | `source-docs/` (any file name) |
| The KDA Federal Noxious Weed Quarantine order | `source-docs/federalnoxiousweeds.pdf`, with its transcript in `source-docs/federal/` |
| The K-State chemical weed control guide | `source-docs/kstate/` |

A new KDA control-method PDF needs no code change. Drop it into `source-docs/`, re-run the importer **online with `--refresh-taxonomy`** (see below), and the weed appears in the app with its sections, herbicide table, biological agents and names.

Things to know when adding documents:

- **The importer decides what a PDF is from its content, not its name.** A control document must have a line beginning "OFFICIAL CONTROL METHODS FOR" and a line that is exactly "DESCRIPTION". A PDF with almost no extractable text is taken to be the scanned federal order. Anything else is listed as `unrecognised` in the sources and the warnings, and adds nothing. The "no code change" promise assumes KDA keeps that title and that heading.
- **Replace, do not add, a revised document.** If two control documents name the same weed, only the one with the later revision date is imported and the importer warns. Delete the old PDF when you add a revised one.
- **The federal order is a scan with no text layer.** The importer reads `source-docs/federal/federalnoxiousweeds.transcript.txt`, a transcript typed from the scan and proofread against it. `federalnoxiousweeds.transcript.notes.md` records how it was made and every oddity kept as printed. A new version of the order needs a new transcript.
- **Spray timing is linked to weeds by name, with `source-docs/kstate/timing-map.json` for the exceptions.** A guide heading that contains a weed's common name is linked to that weed automatically. The map is needed only for headings worded differently (for example "Old World Bluestems" for Caucasian bluestem, or the shared teasel heading). That file also holds the guide's title, citation, column headings and footnotes, typed in from the 2026 edition, and the names of the two tables that are read. A new edition of the guide needs all of those checked.

The other configuration files in `source-docs/`:

| File | Purpose |
|---|---|
| `herbicide-aliases.json` | Tells the importer that two printed spellings are the same active ingredient, so the K-State rows can be lined up with the KDA list. It never supplies a group number or a name shown to the user. |
| `source-notes.json` | Notes about slips in the documents (for example a doubtful group number). The text is kept as printed and the note is shown beside it. |
| `taxonomy/manual-names.json` | Corrections for names the taxonomy services cannot resolve from the printed spelling |
| `taxonomy/cache/` | Saved answers from ITIS, USDA PLANTS and the Pl@ntNet species search, so the importer gives the same result every time |

## Re-running the importer

```
dotnet run --project src/WeedData.Importer
```

This reads every PDF under `source-docs/`, writes `data/weeds.json` and `data/weeds-summary.txt`, and prints the summary. Then:

1. Read `data/weeds-summary.txt`. Check the new weed's row and the warnings at the end.
2. Run `dotnet test KansasWeedId.slnx`.
3. Rebuild the app. On its next start it sees that `weeds.json` changed and reloads the reference data. Your sites, treatments, sightings and identifications are not touched.

Options (put them after `--`, for example `dotnet run --project src/WeedData.Importer -- --refresh-taxonomy`):

| Option | Effect |
|---|---|
| `--source <dir>` | Read documents from another folder |
| `--out <file>` | Write the JSON somewhere else |
| `--refresh-taxonomy` | Go online and look up any names not yet saved in `source-docs/taxonomy/cache/`. Answers already saved are kept. To force a fresh lookup of a name, delete its file in the cache first. |
| `dump <file.pdf> [page]` | Print the positioned text of a PDF, for working out why a document did not parse |

**Without `--refresh-taxonomy` the importer never uses the internet.** Names that are not already in the cache are left unresolved and listed in the warnings. A new weed then has only its printed name, with no accepted name or synonyms, so photo matching for it is unreliable. After adding a new weed PDF or a new federal order, run the importer once online with `--refresh-taxonomy`.

## Getting a Pl@ntNet key

Photo identification uses the Pl@ntNet API.

1. Create a free account at <https://my.plantnet.org/>.
2. In the account's settings, create an API key. If the page asks which domains or addresses may use the key, leave it open for use from an app.
3. Open the app's **Settings** tab, paste the key and choose **Save key**.

The key is kept in the device's secure storage (the Android Keystore, or Windows data protection). It is never written to the database or to source control.

The free plan allows 500 identifications a day. Failed requests that reach the service count too.

### A key built into a personal build

To avoid typing the key on each device, a personal build can carry it. Create `src/KansasWeedId.App/BuildSecrets.Local.cs`:

```csharp
namespace KansasWeedId.App;
public static partial class BuildSecrets
{
    static partial void SetPlantNetApiKey(ref string? key) => key = "your key";
}
```

`.gitignore` excludes this file (`BuildSecrets.Local.cs` and `*.Local.cs`), so it is never committed. A key saved in Settings is used instead of the built-in one. Anyone who has the built app file can extract a built-in key, so do not hand a personal build to other people.

## How the app is put together for later versions

Version 1 has no sign-in, server or usage limits. These sit behind interfaces so they can be added without rewriting screens:

| Interface | Version 1 | What could replace it |
|---|---|---|
| `IPlantIdentifier` | Calls Pl@ntNet directly with the user's key | The app's own server, which holds the key and enforces limits |
| `IReferenceData`, `ISiteRepository`, `ITreatmentRepository`, `ISightingRepository`, `IReminderRepository`, `IIdentificationRepository` | SQLite on the device | A synchronised or server-backed store |
| `ISettingsStore`, `ISecretStore` | Device preferences and secure storage | Account settings |
| `INotificationScheduler`, `ILocationProvider`, `IPhotoStore`, `IFileExporter` | Device services | Test doubles, or other platforms |

Every user record already carries a stable `Uid`, an `UpdatedUtc` time and an unused `OwnerId`, for accounts and sync later.

## Privacy

- Sightings, treatments and photos stay on the device.
- **Nothing is backed up.** Android cloud backup and phone-to-phone transfer are both switched off for the app. Uninstalling it, resetting the phone or moving to a new phone loses the sites, treatment log, sightings, photos, reminders and the saved key. Only sightings can be exported; version 1 has no export for the treatment log.
- There is no field for a landowner's name, a parcel number or an address, and the screens ask you not to type them into notes. A site is a label such as "North pasture". Notes and site labels are exported exactly as typed.
- **Every photo has its location, camera, date and comment data removed when it comes into the app**, by the app itself, whatever the photo picker did. Only the picture and which way up it is are kept. This applies to photos sent to Pl@ntNet, kept with sightings, and exported. A photo file whose structure cannot be followed is refused.
- The GPS point of a sighting is never sent to Pl@ntNet.
- The only way a sighting leaves the device is the export you start yourself. The export contains GPS points. On Android a copy of the last export stays in the app's cache until the next export.
- Notifications show the weed and the task, never the site name.

## What has and has not been tested

- Automated tests cover the importer and Core. Run `dotnet test KansasWeedId.slnx` for the current count (316 when this was written).
- The Windows build was run and every screen was checked, apart from saving a file through the export's Save dialog (the dialog was seen to open).
- **The Android build compiles but has never been run.** No phone or emulator was available. Camera, GPS, notifications, the share sheet and the trimmed Release build are untested on Android.
- Photo identification was checked with a saved Pl@ntNet reply and with one live request that confirmed the key works. No real plant photo has gone through the full path.
- The removal of photo metadata was tested on hand-built files and run over 37 real JPEG files, all of which still opened as pictures afterwards.
- The app icon and splash screen are still the template's.

Debug builds read three environment variables as development aids; none is compiled into Release builds. `KWID_TEST_REPLY` is the path to a saved Pl@ntNet reply: while it is set, every identification returns that file and nothing is sent to Pl@ntNet. `KWID_TEST_PHOTO` is the path to an image that is added and identified when the Identify tab opens. `KWID_START_ROUTE` opens the app on a given screen.

## Assumptions and decisions

Each of these is something the documents or the brief did not settle. They are listed so they can be checked and changed.

### Reading the KDA documents

- **Text is kept as printed, including slips.** Spelling errors, a wrong weed name in a copied paragraph, and a doubtful group number are not corrected. A note is shown beside them instead.
- **Some notes are written by the importer itself, by rule.** Outside the Description, a sentence that names another weed in the set gets the note "This looks like a copy-paste slip in the source" (today: bull thistle naming musk thistle, and Caucasian bluestem naming bur ragweed). A paragraph of 60 characters or more that appears twice gets a "printed twice" note. These are the importer's guesses from matching words, not statements by KDA.
- **State or county-option.** A control document is treated as county-option only when its title block has a line of the form "<NAME> COUNTY, KANSAS". Every other control document is treated as a state noxious weed; the importer does not check a separate list. A county-option weed is shown for the one county its document names (bull thistle: Atchison; Caucasian bluestem: Greenwood). The app does not know whether other counties have adopted it.
- **Weed names.** The common name is read from the document's title. Titles are printed in capitals, so the app shows the name with the capitalisation the document's own sentences use ("Canada thistle"). The scientific name is the first two words (plus any var. or subsp.); what follows is taken as the authority.
- **Revision date and K.A.R. number** are looked for only in the title block and in the top and bottom of each page, standing alone. In a page header or footer the date must start with "Revised". Bull thistle prints a plain date in its title block, so the app says "dated April 20, 2023" instead of "revised".
- **Section headings are recognised by their wording:** DESCRIPTION, PREVENTION OF SPREAD, CONTROL PRACTICES, and Cultural, Mechanical, Chemical and Biological Control, each on a line of its own. Text belongs to the nearest of these headings above it. A heading worded differently in a future document would not be recognised, and its text would stay under the heading before it.
- **Paragraphs are rebuilt from the position of words on the page.** A PDF has no paragraph marks, so the importer decides where paragraphs end from spacing and indentation. Words are never changed; a paragraph break could be in the wrong place.
- **Line ends and bullets.** Where a line ends in a hyphen, the importer joins it to the next line and keeps the hyphen ("6-" + "12 feet" gives "6-12 feet"). Bullet marks are pictures in the PDFs and are not shown; each bullet item becomes its own paragraph.
- **The herbicide table** is found by its heading "Herbicide / Mode of Action". A line under it is a herbicide only when it has a name and, in a separate column, one or more group numbers. Each number is a separate mode-of-action group. A line that does not fit is kept as text and listed in the warnings; it is never turned into a herbicide.
- **Cost-share.** The KDA documents do not mark individual herbicides. Each says in one sentence that the herbicides in its table may be used for cost-share. When the importer finds that sentence, it marks every row of that document's table as on the cost-share list, including the two county-option documents. If a document worded it differently, no row would be marked.
- **Sentences quoted on their own are found by their wording.** The advice to switch herbicides is the first sentence in Chemical Control containing "mode of action" or "modes of action". The rule on combining methods is the first sentence containing "must be used together". A document that words either point differently is treated as not having the sentence.
- **Only two of the 18 KDA documents contain the sentence recommending switching modes of action** (field bindweed and hoary cress). For other weeds the app quotes that sentence and says which document it is from.
- **Timing printed in a KDA control document is shown as timing.** Amur honeysuckle's document gives application timing itself; the app shows that paragraph word for word, and offers a spray-date reminder for it.
- **Johnsongrass, primisulfuron.** The KDA table prints mode-of-action group 1; every other sulfonylurea in that table is group 2, and the K-State guide prints 2. The app uses the printed 1 and shows a note wherever rotation relies on it.
- **Musk thistle's K.A.R. citation** is printed as 4-8-27 with no subsection letter. It is stored as printed and may have been superseded.
- **Bull thistle's authority** is printed as "Zouhar, Kris.", which reads like a literature reference. Kept as printed.
- **Leafy spurge** is named *Euphorbia virgata* in the KDA document; USDA PLANTS uses *Euphorbia esula*. Both names are matched during identification.
- **Bur ragweed** is printed *Ambrosia grayii*; the accepted spelling is *Ambrosia grayi*. Pl@ntNet does not know this species at all, so a photo of it cannot be identified by the service. Use the manual key.

### The manual key

- **Growth form and flower colour** are found by word in each document's Description section and shown with the sentence they came from. Nothing is added from general knowledge. Growth form is one of grass, forb, shrub, tree or vine. Five documents state none: the two teasels, diffuse and spotted knapweed, and bull thistle. Those weeds stay in view as "cannot be ruled out".
- **Flowering months** come from one sentence in each Description: the first that says "flowering" and names a month or "frost". The range runs from the first month named to the last.
- **The month means "in flower this month".** A month outside the printed range rules the weed out, so leave the month at "Any" for a plant that is not in flower. "Frost" is not a month: where a document prints "until frost", the starting month matches, later months are "cannot be ruled out", and earlier months rule the weed out.
- The documents use their own colour words. A flower you would call pink may be printed as purple or rose, so the ruled-out list is always available to check.

### The federal order

- **The transcript** was typed from the scan by reading page images, not from any other copy of the federal list. It records what is printed, including errors.
- **The order contains no instruction to report a find.** The app's "report it to the Kansas Department of Agriculture" line is the app's wording, and says so.
- **Whole-genus entries.** Five entries cover a whole genus (*Aeginetia*, *Alectra*, *Cuscuta*, *Orobanche*, *Striga*). Any identified plant in one of those genera is matched to the entry by its genus name. For *Cuscuta* and *Orobanche* the order lists species it leaves out; a plant is treated as left out only when its name is a printed exception or a synonym of one in ITIS. Any other dodder or broomrape is treated as covered.

### The K-State guide

- **Only two tables are read:** "Herbicides for Noxious Weeds" and "Herbicides for Rangeland Weeds". They give rows for six of the state noxious weeds, the teasels, and Old World bluestems (shown for Caucasian bluestem). Amur honeysuckle shows its own document's timing. The other eight weeds show "Timing not loaded, see product label."
- **Rows are shown whole:** product and rate, active ingredient, and comments, with the page number. A row whose active ingredient is not on the weed's KDA list says so.
- **Line-end hyphens in the guide are removed.** The guide splits words at line ends ("appli-" / "cation"). In the comments column the importer joins the halves when the next line starts with a lower-case letter. The hyphen is kept after the word beginnings listed in `timing-map.json` (non, restricted, flat, mid, full, pre, post, cool, warm, broad) and after a number. This is the one place where printed text is altered, and it is a judgement: a real hyphenated term outside that list would lose its hyphen.
- **All forms of 2,4-D are treated as one active ingredient** when lining guide rows up with the KDA list ("2,4-D", "2,4-D amine", "2,4-D LVE", "2,4-D LV Ester"). Names and groups shown to you are still as printed.
- The small raised 1 and 2 that the guide prints in its column headings are left out.

### Names used to match identification results

- Accepted names and synonyms come from ITIS, USDA PLANTS and Pl@ntNet's own species list. Their citations are shown at the bottom of the app's Settings tab.
- **A name is only a firm match when it belongs to the regulated plant alone.** A broader name, a misapplied name, a species standing for a regulated variety, or a name the sources disagree about gives "Possible match", never "Regulated".
- **Subspecies and varieties.** The KDA documents list each weed at species level. The importer treats every subspecies and variety of that species in ITIS or USDA PLANTS as the same regulated weed. The documents do not say this; it is this app's reading of a species-level listing. For federal entries only the printed name and its direct synonyms are used.
- **Newer names for federal entries give a possible match only.** Where ITIS now files a printed federal name under a different accepted name (for example *Acacia nilotica* under *Vachellia nilotica*, or the *Pennisetum* entries under *Cenchrus*), the newer name is treated as broader. It is often the name Pl@ntNet returns, so these plants show "Possible match".
- **Names from Pl@ntNet.** For each printed name the importer asks Pl@ntNet's public species search. If it returns exactly one species under a different name, that name is taken as the one Pl@ntNet uses and counts as a firm match with no second source confirming it. If it returns several, none is used. Two federal entries were left without a Pl@ntNet name because ITIS and Pl@ntNet disagree.
- **Native arrowhead (*Sagittaria latifolia*)** is not linked to the federal *Sagittaria sagittifolia*, because ITIS merges them and Pl@ntNet keeps them apart.
- **Yellow foxtail (*Setaria pumila*)** shows as a possible match to a federal entry. This may raise false alarms on a common plant.
- **A result that names only a genus, or a hybrid,** is never a firm match.

### Identification

- **The three outcomes use two thresholds chosen for the app.** The service's first choice being a firmly listed name at 50% or more gives "Regulated weed in Kansas". A listed name anywhere in the top three at 5% or more gives "Possible match, confirm by description". Otherwise "Not on the regulated lists".
- **"Regulated weed in Kansas" covers all three lists**, because the brief allows exactly three outcomes. Under the headline the app says which list: the Kansas list, the county-option list with its county ("not the statewide noxious weed list"), or the federal quarantine list ("not the Kansas noxious weed list").
- **There are results outside the three outcomes.** If Pl@ntNet recognises no plant, the app says so and shows no outcome. If Pl@ntNet refuses the photos, the request is not kept and the photos stay on screen to be replaced.
- The app never states an identification as certain. Percentages are capped at "over 99%" on screen and 99 in the export.
- **What is sent:** the photos, a plant-part hint for each (auto unless you choose leaf, flower, fruit or bark), the flora and the key, over HTTPS. Results are requested in English. The three candidates with the highest scores are kept and matched. Common names beside a candidate are Pl@ntNet's, not the documents'.
- The default Pl@ntNet flora is `all`. It can be changed in Settings.
- **Photos are reduced when they come into the app:** no more than 1600 pixels on the long side, JPEG quality 85. That reduced copy is what a sighting keeps and what the export contains. Up to five photos per request, JPEG or PNG only.
- **A request waits on the device when it cannot be answered:** no signal, no key, the key or flora refused, the day's allowance used up, or a fault at Pl@ntNet. It is not sent automatically in the background. "Send waiting photos" sends the oldest first and stops at the first problem that would affect every request.
- **Every identification and its photos are kept until you delete them.** The Identify tab lists the 20 most recent, with a button to show all.
- **Opening an earlier result matches it against the lists as they are now.** If `weeds.json` has changed since, the outcome can differ from the one recorded at the time.
- **Photos added but never sent or saved are deleted** the next time the app starts.
- **Look-alike warnings** name only other weeds on the loaded lists, chosen by rule: the same last word in a common name (the thistles, the teasels, the knapweeds) or the same genus. The grouping is the app's, and is labelled that way. The documents name no look-alikes, so a weed such as Johnsongrass or kudzu shows no warning.

### Treatment log, rotation and poor performance

- Rotation is tracked per site and per weed. A treatment of another weed at the same site does not count.
- A tank mix or pre-mix counts as each of its groups.
- "Same group as your last treatment" compares with the most recent date logged. Earlier use of a group is noted separately.
- A herbicide that is not on the weed's KDA list can be logged by typing its name and its group number from the product label. With no group typed, rotation cannot be checked for it, and the app says so wherever it names unused groups.
- The log records treatments already made. A treatment cannot be dated in the future, and a follow-up cannot be dated before its treatment.
- **The "Suspected poor herbicide performance" plan is shown when** two or more treatments with different groups had poor control, **or** every group on the weed's KDA list has been tried and at least one follow-up was poor. The brief's second condition did not mention a poor result; it was added so that a weed with one listed group does not show the plan after a successful treatment.
- One poor tank mix counts as one failed treatment, not as two groups.
- Only a follow-up recorded as "Poor control" counts. "Fair" does not.
- **The plan's own sentences are the app's wording,** following the brief: "This is not a diagnosis of herbicide resistance. Poor control also comes from timing, rate and coverage." and the prompt to contact the county weed director. Neither sentence is in the KDA documents, and the documents give no contact details.
- Where a document has no single sentence on combining methods, the plan quotes its whole Control Practices section.
- **Growth stage is free text.** The documents use many different stage words and the app does not impose a list.
- "Where the product label differs, the label governs", shown above the K-State rows, is also the app's sentence.

### Reminders

- Reminders are off by default. The Settings switch only decides whether "remind me" starts ticked on a new treatment.
- The follow-up date is pre-filled 21 days after the treatment. The figure is the app's default, changeable in Settings; the documents give no interval.
- Reminders fire at 8:00 in the morning, local time.
- **A spray-date reminder uses a date you pick.** The guide's timing is prose ("apply during rosette stage"), and the app does not turn it into a calendar date. The reminder is offered only for weeds with timing loaded, from the guide or from the weed's own KDA document.
- On Windows the app cannot post a notification later, so reminders show in the Log tab only.
- On Android an alarm is inexact and may arrive a little after 8:00. If notification permission is refused, the reminder is still saved and shows in the Log tab; it notifies if permission is granted later. A reminder missed while the phone was off is delivered once when it restarts.

### Sightings and export

- The GPS point is read when you choose "Use my location", or straight away on a blank new sighting if the app is already allowed to read location. Coordinates can also be typed, in decimal degrees.
- **A sighting made from a photo identification gets no GPS point automatically.** The identification does not record one, and the photos may have been taken somewhere else earlier. Choose "Use my location" only if you are still at the plant.
- An approximate-only location grant on Android is used, and the wider accuracy is shown.
- A sighting made from a photo identification is linked to a regulated weed only when the outcome was "Regulated" or "Possible". You can change the plant before saving.
- A sighting cannot be dated in the future and holds up to five photos.
- **The export always contains every sighting.** There is no filter by date, weed or site.
- The CSV is UTF-8 with a byte-order mark, one row per sighting, numbers with a full stop as the decimal mark, times in the device's local time with the same moment in UTC beside it. Text you typed that begins with `=`, `+`, `-` or `@` is given a leading apostrophe so a spreadsheet does not run it as a formula.
- "Export CSV with photos" adds the photo files in a zip. The CSV names each photo by its file name.
- On Android the export goes to the share sheet. On Windows a Save dialog asks where to put it, because the Documents folder is often synchronised to a cloud service.

### Stored data

- The app reloads the weed data at start-up whenever the bundled `weeds.json` differs from the one last loaded. Your own records are never touched by a reload.
- A `weeds.json` that is empty or malformed is refused and the app shows the error instead of the weed lists.
- If a weed is removed from the documents, treatments and sightings that name it keep their saved name. Such a treatment can still have its follow-up recorded, but rotation is not checked for it.
- A database written by a newer version of the app is not opened by an older one.
- Typed text is limited in length (80 characters for names and growth stage, 1,000 for notes).

### Platform

- .NET 11 was the newest stable SDK on the build machine.
- The Windows build is unpackaged (a plain `.exe`), which is why it has no scheduled notifications.
- Android 7.0 (API 24) is the oldest supported version.
