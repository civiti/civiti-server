# Address search and sector lookup

`/api/places` answers two questions for the report screen of the mobile app:

- **suggest**: what address, street or landmark in București is being typed?
- **reverse**: which sector and which address is this point on the map?

It runs on data shipped with the server. There is no outside provider, no key and no cost per
request, and what people type and where they are stays on our server, which logs neither.

The endpoints are described in [api-specification.md](../api-specification.md#-places-endpoints) and in Swagger.
They only help to fill in the form; creating and editing issues does not depend on them.

## Parts

| Where | What |
|---|---|
| `Civiti.Application/Services/IPlaceSearch.cs` | The interface. Another source of addresses can replace this one behind it. |
| `Civiti.Infrastructure/Services/Places/OsmPlaceSearch.cs` | Loads the data once and answers. |
| `PlaceSearchWarmupService` | Starts the load in the background after start-up. A request that comes earlier waits for the same load. If loading fails, the error is logged, the rest of the API runs, the request gets a 503 and the next one tries again. |
| `PlaceIndex.cs` | Ranking, texts, and the rules for the address of a point. |
| `PlaceQuery.cs`, `PlaceText.cs` | Reading what was typed: abbreviations, ranks, numbers, sector. |
| `NameIndex.cs` | Comparing the words with every name. |
| `HouseNumbers.cs` | The position of a number, known or estimated. |
| `StreetMap.cs`, `SectorMap.cs` | The nearest street and number; the sector and its borders. |
| `Data/bucharest-places.bin.gz` | The data, embedded in the assembly. |
| `scripts/build-places-data.py` | Builds that file. |
| `Civiti.Api/Infrastructure/Configuration/PlacesLogFilter.cs` | Keeps the query string of these endpoints out of the log. |

## The data

| | Source | Licence |
|---|---|---|
| 5,207 streets, 136,336 house numbers, 3,331 landmarks, 162 outlines of parks, cemeteries and lakes | OpenStreetMap, state of 2026-12-23 | [ODbL 1.0](https://opendatacommons.org/licenses/odbl/1-0/) |
| Borders of the six sectors, not simplified | ANCPI, version 20260709 | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) |

- **Show the credit.** Every answer has an `attribution` text. It has to be visible wherever the results are.
- The file is a database derived from OpenStreetMap, so it is itself under the ODbL. `NOTICE.txt` next to it says so and has to stay with it.
- Only what lies inside the six sectors is kept.
- Pieces of a street with the same name are joined when they are less than 500 m apart. Otherwise they are different streets, told apart in the list by sector and, inside one sector, by neighbourhood.
- An address whose street is not drawn under that name goes to a street with a very similar name within 150 m (a spelling variant), or else becomes a street known only from its numbers.
- A few driveways are drawn with a house number in their name ("Drumul Crăițelor 258"). They are joined to the street itself, and such a number in an address counts as its house number. Numbers that belong to the name ("Bulevardul 1 Mai", "Anul 1864") stay in it.

### Rebuilding

```bash
python3 scripts/build-places-data.py --cache /tmp/places-cache-$(date +%F)
dotnet test Civiti.Tests/Civiti.Tests.csproj -c Release
```

It needs Python 3 and nothing else. It downloads about 35 MB into the cache folder and takes a few
minutes, most of them waiting for Overpass; when Overpass is busy the script waits and tries again.
Files already in the folder are not downloaded again, and the same folder always gives the same
bytes. So start from an empty folder, and do not change what the script asks for halfway: the committed
file has to come from one run of the committed script. A few tests name real addresses and may need a
new example after a rebuild. The script prints the counts and the date of the data; copy them to
`NOTICE.txt` and the table above.

Once or twice a year is enough: streets change slowly.

## How suggestions are found

1. **Clean up**: lower case, no diacritics (comma or cedilla), punctuation out, every kind of dash the same.
2. **Split and expand**: "bd", "b-dul", "șos.", "p-ța" and the like become the street type; "sg maj", "gen", "dr" become the rank. "dr" stays both Doctor and Drumul. Block, staircase, floor, flat, postcode and "Municipiul" before București are dropped; "sector 4" is taken out and used as a preference.
3. **Read the number in every possible way.** In "13 septembrie 90" and "1 decembrie 1918 12" only the street names tell which number is the house, so each reading is scored and the best one wins. "49-53" is one number; "1918-12" is two, because no building spans more than 100 numbers. "carol 1-20" can be both, and is number 20 when a name fits that.
4. **Compare every name.** Words may be in any order, so "septembrie 13, 90" is number 90 on Calea 13 Septembrie. Only a number typed after the house number has to stand where it stands in the name: "15 noiembrie 19" is not number 15 on Strada 19 Noiembrie. Words spelled exactly are paired first, then the longest, so that in "george georgescu" each finds its own. A word matches when it is the same, the start of a longer word, the same word with another ending, or one typing mistake away (two from 8 letters). A typed 1 also matches the numeral in "Carol I". A rank or street type may be missing or wrong; any other word must match. Only if nothing is found, one unknown word is forgiven.
5. **Rank**, in this order of weight: how much of the name was typed and how well it fits; whether the number exists on that street; distance to the given position; how long and important the street is. The shorter the text, the more the last two count. Streets come before landmarks unless the text names one ("parcul ...", "metrou ..."). A street whose own name was typed in full comes before those that have it only as another or former name; for these the second line says which name matched ("alt nume", "nume vechi"). The exception is a house number that only the second kind has: "Calea Dorobanți 168" is on Calea Dorobanților.
6. **Trim**: with a clear answer the guesses are left out, so the list can be shorter than the limit.

A house number is never dropped or changed; a number that cannot be a house number (0, 14000) gives no
suggestions unless it is part of a name. Of two numbers after the name ("14/3", "14 3") the second is a
flat ("carol davila 1/20"), unless the first belongs to the name ("carol 1/20"). If the number is known, `isExact` is true. If
not, the position is estimated between its neighbours, on the street, and `isExact` is false. A number
inside a known range (51 in 49-53) counts as known.

Some numbers are in the data more than once. When all copies are within 150 m they are entrances of one
building or estate, and the most central one is used. When they are farther apart, `isExact` is false and
the copy nearest to the given position is used, or without a position the one closest to the
neighbouring numbers.

## How the address of a point is found

1. The sector, from the ANCPI polygons. Outside all six there is no address.
2. The street the point is **on**: the distance to the middle of each street, measured against its width. The nearest building is not used first, because it often belongs to the street behind.
3. The nearest number on that street, up to about 45 m from the kerb. Farther than that, the street alone.
4. More than 15 m from any kerb, a building with a number within 20 m wins. More than 25 m away and inside a park, cemetery or lake, its name is the address. Beyond 300 m from a street there is only the sector.

`nearDistrictBorder` is true when another sector is within 30 m, about the error of a phone's position.

## Measured

On the data above, Release build, on a development machine:

| | |
|---|---|
| Load, in the background | 0.2 to 0.5 s |
| Memory | 13 MB for the index; the process grows by about 35 MB while loading |
| One search | half within 0.5 ms, 95 of 100 within 3 ms |
| 200 random streets of the official register, those that exist in OpenStreetMap | 185 of 185 first by name, 114 first and 154 among five from 5 letters |
| 3 letters and a position within 1 km, 200 streets | 161 first, 196 among five |
| All 5,183 street names, typed in full | every one among the five; first except for 10 that are in the data in two spellings |
| 200 random addresses | 200 first in the list, 196 with `isExact`; the other 4 are numbers with copies more than 150 m apart |
| Numbers with such copies | 811 of 131,315 |
| One typing mistake, 200 streets | 198 first, 200 among five |
| 200 random points on a street | 200 the same street; 193 when moved 5 m aside |
| Estimated positions between two known numbers, by hiding 3,702 of them | half within 10 m, 95 of 100 within 65 m |
| The same past the end of the known numbers, 288 of them | half within 19 m, 95 of 100 within 120 m |

## Limits

- It covers the six sectors only, not Ilfov.
- It knows what OpenStreetMap knows. About 8 of 100 streets of the official register (2021) are missing or written differently, and 570 streets have no house numbers; there every number is an estimate.
- One number can be on many buildings (61 in one new estate), so the position can be that of another building of the estate.
- An estimate can be far off where the numbers on a street do not follow each other; that is why `isExact` is false.
- Five letters are often not enough: up to a hundred streets can share them. A position helps more than another letter.
- The sector comes from the point, not from the address. On a street that is itself the border the two sides are in different sectors, which is what `nearDistrictBorder` is for.
